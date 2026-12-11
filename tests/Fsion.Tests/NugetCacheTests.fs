module Fsion.Tests.NugetCacheTests

open System
open System.IO
open System.Text.Json
open Xunit
open Fsion.Tests.TestInfra

let private diagnosticLocations (json: string) =
    use document = JsonDocument.Parse json
    let diagnostics = document.RootElement.GetProperty("diagnostics")
    [ for diagnostic in diagnostics.EnumerateArray() ->
          diagnostic.GetProperty("file").GetString(), diagnostic.GetProperty("startLine").GetInt32() ]

let private cacheEntries (directory: string) =
    if Directory.Exists directory then
        Directory.GetFiles(directory, "*.json")
    else
        [||]

[<Collection("NuGet")>]
type NugetCacheTests() =
    [<Fact>]
    member _.``cached nuget directives skip official resolution on a later daemon generation`` () =
        withContext "nuget-cache" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-cache-store"
            let packageId = uniquePackageId "fsioncache"
            let firstPackages = Path.Combine(directory, "packages-first")
            let secondPackages = Path.Combine(directory, "packages-second")

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed

                writeFile
                    directory
                    "first.fsx"
                    ("#r \"nuget: " + packageId + ", 1.0.0\"\n"
                     + "printfn \"first=%s\" (FsionTinyPkgNs.Greeter.Hello())\n")

                writeFile
                    directory
                    "second.fsx"
                    ("#r \"nuget:  " + packageId + ",1.0.0\"\n"
                     + "printfn \"second=%s\" (FsionTinyPkgNs.Greeter.Hello())\n")

                let firstEnvironment = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", firstPackages ]

                let warmup = context.Run([ "warmup" ], timeoutMs = 180000, extraEnv = firstEnvironment)
                Assert.Equal(0, warmup.ExitCode)

                let first = context.Run([ "first.fsx" ], timeoutMs = 240000, extraEnv = firstEnvironment)
                Assert.Equal(0, first.ExitCode)
                Assert.Equal("first=tiny-package-ok", first.Stdout.Trim())

                let cacheFiles = Directory.GetFiles(cacheDirectory, "*.json")
                Assert.True(cacheFiles.Length > 0, "the resolution cache did not persist an entry")
                Assert.Contains("references", (File.ReadAllText cacheFiles.[0]))

                let stopped =
                    context.Run([ "daemon"; "stop" ], timeoutMs = 60000, extraEnv = firstEnvironment)

                Assert.Equal(0, stopped.ExitCode)

                purgeDependencyManagerCache packageId
                Directory.Move(feed, feed + "-away")

                let secondEnvironment = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", secondPackages ]

                let warmupSecond = context.Run([ "warmup" ], timeoutMs = 180000, extraEnv = secondEnvironment)
                Assert.Equal(0, warmupSecond.ExitCode)

                let second = context.Run([ "second.fsx" ], timeoutMs = 240000, extraEnv = secondEnvironment)
                Assert.Equal(0, second.ExitCode)
                Assert.Equal("second=tiny-package-ok", second.Stdout.Trim())
                Assert.False(
                    Directory.Exists secondPackages,
                    "the cached run restored packages instead of feeding cached references"
                )
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``a nuget directive inside a comment or string is neither rewritten nor cached`` () =
        withContext "nuget-extraction" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-extraction-cache"
            let packageId = uniquePackageId "fsionextract"

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed

                let script =
                    String.concat
                        "\n"
                        [ "(*"
                          "#r \"nuget: " + packageId + ", 1.0.0\""
                          "*)"
                          "let text = \"\"\""
                          "#r \"nuget: " + packageId + ", 1.0.0\""
                          "\"\"\""
                          "printfn \"ok=%b\" (text.Contains \"nuget:\")" ]

                writeFile directory "commented.fsx" script

                let result =
                    context.Run([ "commented.fsx" ], timeoutMs = 180000, extraEnv = [ "FSION_CACHE_DIR", cacheDirectory ])

                Assert.Equal(0, result.ExitCode)
                Assert.Equal("ok=true" + Environment.NewLine, result.Stdout)
                Assert.Equal(0, Directory.GetFiles(cacheDirectory, "*.json").Length)
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``cached nuget hits preserve source line numbers and subdirectory __SOURCE_DIRECTORY__`` () =
        withContext "nuget-line-numbers" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-line-numbers-cache"
            let packageId = uniquePackageId "fsionlines"
            let packagesDirectory = Path.Combine(directory, "packages")
            let subdirectory = Path.Combine(directory, "sub")
            let environment = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", packagesDirectory ]

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed

                writeFile
                    subdirectory
                    "srcdir.fsx"
                    ("#r \"nuget: "
                     + packageId
                     + ", 1.0.0\"\n"
                     + "printfn \"%s|%s\" __SOURCE_DIRECTORY__ (FsionTinyPkgNs.Greeter.Hello())\n")

                let subdirRun =
                    context.Run([ Path.Combine("sub", "srcdir.fsx") ], timeoutMs = 180000, extraEnv = environment)

                Assert.Equal(0, subdirRun.ExitCode)
                Assert.Equal((subdirectory + "|tiny-package-ok").ToLowerInvariant(), subdirRun.Stdout.Trim().ToLowerInvariant())

                let source =
                    "#r \"nuget: " + packageId + ", 1.0.0\"\n" + "let value = 1\n" + "let bad: int = \"nope\""

                let brokenPath = Path.Combine(subdirectory, "broken.fsx")
                writeFile subdirectory "broken.fsx" (source + "\n")

                let firstFile =
                    context.Run([ "--json"; Path.Combine("sub", "broken.fsx") ], timeoutMs = 180000, extraEnv = environment)

                Assert.Equal(1, firstFile.ExitCode)
                Assert.True(Directory.GetFiles(cacheDirectory, "*.json").Length > 0, "the first run did not persist a cache entry")
                let firstLocations = diagnosticLocations firstFile.Stdout
                Assert.Contains(firstLocations, fun (file, line) -> line = 3 && String.Equals(file, brokenPath, StringComparison.OrdinalIgnoreCase))

                let cachedFile =
                    context.Run([ "--json"; Path.Combine("sub", "broken.fsx") ], timeoutMs = 120000, extraEnv = environment)

                Assert.Equal(1, cachedFile.ExitCode)
                let cachedLocations = diagnosticLocations cachedFile.Stdout
                Assert.Contains(cachedLocations, fun (file, line) -> line = 3 && String.Equals(file, brokenPath, StringComparison.OrdinalIgnoreCase))

                let cachedEval = context.Run([ "--json"; "-e"; source ], timeoutMs = 120000, extraEnv = environment)
                Assert.Equal(1, cachedEval.ExitCode)
                let evalLocations = diagnosticLocations cachedEval.Stdout
                Assert.Contains(evalLocations, fun (file, line) -> line = 3 && file = "eval.fsx")
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``a short --timeout on a cold nuget cache miss neither drains the daemon nor fails fast typical code`` () =
        withContext "nuget-cold-timeout" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-timeout-cache"
            let packageId = uniquePackageId "fsiontimeout"
            let packagesDirectory = Path.Combine(directory, "packages")
            let environment = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", packagesDirectory ]

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed

                let warmup = context.Run([ "warmup" ], timeoutMs = 180000, extraEnv = environment)
                Assert.Equal(0, warmup.ExitCode)
                let daemonPid = context.DaemonPid()
                Assert.True(daemonPid.IsSome, "daemon was not reported as running")

                writeFile
                    directory
                    "timed-nuget.fsx"
                    ("#r \"nuget: "
                     + packageId
                     + ", 1.0.0\"\n"
                     + "printfn \"%s\" (FsionTinyPkgNs.Greeter.Hello())\n")

                let result =
                    context.Run([ "--timeout"; "500"; "timed-nuget.fsx" ], timeoutMs = 240000, extraEnv = environment)

                Assert.Equal(0, result.ExitCode)
                Assert.Equal("tiny-package-ok" + Environment.NewLine, result.Stdout)
                Assert.Equal(daemonPid, context.DaemonPid())
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``nuget directive text inside string literals is preserved without resolving or caching`` () =
        withContext "nuget-string-literals" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-string-cache"
            let packageId = uniquePackageId "fsionstring"
            let packagesDirectory = Path.Combine(directory, "packages")

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed
                writeFile directory "expected-content.txt" ("\n#r \"nuget: " + packageId + ", 1.0.0\"\n")

                writeFile
                    directory
                    "literals.fsx"
                    (String.concat
                        "\n"
                        [ "let c, s = '\"', \"\"\""
                          "#r \"nuget: " + packageId + ", 1.0.0\""
                          "\"\"\""
                          "let raw = $$\"\"\""
                          "#r \"nuget: " + packageId + ", 1.0.0\""
                          "\"\"\""
                          "let expected = System.IO.File.ReadAllText(System.IO.Path.Combine(__SOURCE_DIRECTORY__, \"expected-content.txt\"))"
                          "printfn \"%d|%b|%b|%b|%b\" (int c) (s = expected) (raw = expected) (s.Contains \"nuget:\") (raw.Contains \"nuget:\")" ])

                let result =
                    context.Run(
                        [ "literals.fsx" ],
                        timeoutMs = 180000,
                        extraEnv = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", packagesDirectory ])

                Assert.Equal(0, result.ExitCode)
                Assert.Equal("34|true|true|true|true" + Environment.NewLine, result.Stdout)
                Assert.Equal("", result.Stderr)
                Assert.Empty(cacheEntries cacheDirectory)
                Assert.False(Directory.Exists packagesDirectory, "a nuget directive inside a string literal was resolved")
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``nuget directives inside an inactive conditional are skipped without restoring`` () =
        withContext "nuget-inactive-conditional" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-conditional-cache"
            let packageId = uniquePackageId "fsionconditional"
            let missingPackageId = uniquePackageId "fsionmissingpkg"
            let packagesDirectory = Path.Combine(directory, "packages")

            try
                let feed = createTinyPackage directory packageId
                writeNugetConfig directory feed

                writeFile
                    directory
                    "inactive.fsx"
                    ("#if !INTERACTIVE\n#r \"nuget: " + packageId + ", 1.0.0\"\n#endif\nprintfn \"skipped-ok\"\n")

                let result =
                    context.Run(
                        [ "inactive.fsx" ],
                        timeoutMs = 180000,
                        extraEnv = [ "FSION_CACHE_DIR", cacheDirectory; "NUGET_PACKAGES", packagesDirectory ])

                Assert.Equal(0, result.ExitCode)
                Assert.Equal("skipped-ok" + Environment.NewLine, result.Stdout)
                Assert.Equal("", result.Stderr)
                Assert.Empty(cacheEntries cacheDirectory)
                Assert.False(Directory.Exists packagesDirectory, "an inactive nuget directive was resolved")

                writeFile
                    directory
                    "inactive_missing.fsx"
                    ("#if !INTERACTIVE\n#r \"nuget: " + missingPackageId + ", 1.0.0\"\n#endif\nprintfn \"missing-skipped-ok\"\n")

                let missing =
                    context.Run(
                        [ "inactive_missing.fsx" ],
                        timeoutMs = 120000,
                        extraEnv = [ "FSION_CACHE_DIR", cacheDirectory ])

                Assert.Equal(0, missing.ExitCode)
                Assert.Equal("missing-skipped-ok" + Environment.NewLine, missing.Stdout)
                Assert.Equal("", missing.Stderr)
                Assert.Empty(cacheEntries cacheDirectory)
            finally
                purgeDependencyManagerCache packageId
                purgeDependencyManagerCache missingPackageId
                tryDeleteDirectory cacheDirectory)

    [<Fact>]
    member _.``a failed nuget resolution keeps daemon log lines out of script stderr`` () =
        withContext "nuget-log-isolation" (fun context directory ->
            let cacheDirectory = createTempDir "nuget-log-cache"
            let packagesDirectory = Path.Combine(directory, "packages")
            let emptyFeed = createTempDir "nuget-empty-feed"
            let packageId = uniquePackageId "fsionnosuchpkg"

            try
                writeNugetConfig directory emptyFeed

                writeFile
                    directory
                    "missing-package.fsx"
                    ("#r \"nuget: " + packageId + ", 1.0.0\"\nprintfn \"unreachable\"\n")

                let result =
                    context.Run(
                        [ "missing-package.fsx" ],
                        timeoutMs = 240000,
                        extraEnv =
                            [ "FSIOND_LOG", null
                              "FSION_CACHE_DIR", cacheDirectory
                              "NUGET_PACKAGES", packagesDirectory ])

                Assert.Equal(1, result.ExitCode)
                Assert.Equal("", result.Stdout)
                Assert.Contains(packageId, result.Stderr)
                Assert.DoesNotContain("[error] nuget resolution failed:", result.Stderr)
                Assert.DoesNotContain("[error]", result.Stderr)
                Assert.DoesNotContain("[info]", result.Stderr)
                Assert.DoesNotMatch(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", result.Stderr)
                Assert.Empty(cacheEntries cacheDirectory)
            finally
                purgeDependencyManagerCache packageId
                tryDeleteDirectory emptyFeed
                tryDeleteDirectory cacheDirectory)
