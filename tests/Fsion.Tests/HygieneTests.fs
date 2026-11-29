module Fsion.Tests.HygieneTests

open System
open System.IO
open System.Reflection.PortableExecutable
open Xunit
open Fsion.Tests.TestInfra
[<Fact>]
let ``warm runs write no temporary dll files into the daemon temp directory`` () =
    withContext "hygiene-tmp" (fun context directory ->
        let watchDirectory = createTempDir "hygiene-watch"

        try
            let extraEnvironment =
                [ "TMP", watchDirectory
                  "TEMP", watchDirectory ]

            let warmup = context.Run([ "warmup" ], timeoutMs = 120000, extraEnv = extraEnvironment)
            Assert.True(warmup.ExitCode = 0, "warmup failed: " + warmup.Stderr)
            for round in 1 .. 3 do
                let name = "run" + string round + ".fsx"
                writeFile directory name ("printfn \"round-" + string round + "\"\n")
                let result = context.Run([ name ], timeoutMs = 60000, extraEnv = extraEnvironment)
                Assert.Equal(0, result.ExitCode)
                Assert.Equal("round-" + string round + Environment.NewLine, result.Stdout)

            let dllFiles = Directory.GetFiles(watchDirectory, "*.dll", SearchOption.AllDirectories)

            Assert.True(
                dllFiles.Length = 0,
                "unexpected temporary dll files: " + String.Join(", ", dllFiles)
            )

            let scriptDirectoryDllFiles = Directory.GetFiles(directory, "*.dll", SearchOption.AllDirectories)

            Assert.True(
                scriptDirectoryDllFiles.Length = 0,
                "unexpected dll files in the script directory: "
                + String.Join(", ", scriptDirectoryDllFiles)
            )
        finally
            tryDeleteDirectory watchDirectory)

[<Fact>]
let ``stdout and stderr are captured on their own streams without cross-talk`` () =
    withContext "hygiene-streams" (fun context directory ->
        writeFile
            directory
            "streams.fsx"
            ("for i in 1 .. 20 do\n"
             + "    printfn \"out-%d\" i\n"
             + "    eprintfn \"err-%d\" i\n")

        let expected = runFsi directory [ "streams.fsx" ] None
        let actual = context.Run [ "streams.fsx" ]
        Assert.Equal(expected.ExitCode, actual.ExitCode)
        Assert.Equal(expected.Stdout, actual.Stdout)
        Assert.Equal(expected.Stderr, actual.Stderr)
        Assert.DoesNotContain("err-", actual.Stdout)
        Assert.DoesNotContain("out-", actual.Stderr))

[<Fact>]
let ``hot-path Zig shim executes warm eval, file, and stdin without FSION_CONFIG_DIR and stays zero-advapi32 on Windows`` () =
    if OperatingSystem.IsWindows() then
        // Guard against accidentally pulling advapi32/ucrt/shell32 into the zero-CRT Zig client.
        use stream = File.OpenRead fsionBinary
        use pe = new PEReader(stream)
        let headers = pe.PEHeaders
        let importDir = headers.PEHeader.ImportTableDirectory
        Assert.True(importDir.Size > 0, "expected PE import table in fsion.exe")
        let mutable offset = 0
        let importedDlls = ResizeArray<string>()
        let readCString (rva: int) =
            let section = pe.GetSectionData(rva)
            let bytes = section.GetContent()
            let mutable len = 0
            while len < bytes.Length && bytes.[len] <> 0uy do
                len <- len + 1
            System.Text.Encoding.ASCII.GetString(bytes.AsSpan(0, len))
        let tableBytes = pe.GetSectionData(importDir.RelativeVirtualAddress).GetContent()
        while offset + 20 <= tableBytes.Length do
            let nameRva = BitConverter.ToInt32(tableBytes.AsSpan(offset + 12, 4))
            if nameRva = 0 then
                offset <- tableBytes.Length
            else
                importedDlls.Add((readCString nameRva).ToLowerInvariant())
                offset <- offset + 20
        Assert.NotEmpty(importedDlls)
        for dll in importedDlls do
            Assert.True(
                dll = "kernel32.dll" || dll = "ntdll.dll",
                $"unexpected DLL import in fsion.exe (must stay kernel32/ntdll only): {dll}"
            )

    withContext "zig-hot-path" (fun context directory ->
        let warm = context.Run([ "warmup" ], timeoutMs = 120000)
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        // Clear FSION_CONFIG_DIR and FSION_PRELUDE so the Zig shim takes the direct IPC fast path
        // (never falling back to fsion-cli).
        let hotEnv = [ "FSION_CONFIG_DIR", null; "FSION_PRELUDE", null ]

        let evalRes = context.Run([ "-e"; "printfn \"%s\" (String.concat \"|\" fsi.CommandLineArgs)"; "arg1"; "arg2" ], timeoutMs = 60000, extraEnv = hotEnv)
        Assert.True(evalRes.ExitCode = 0, evalRes.Stderr)
        Assert.Equal("eval.fsx|arg1|arg2" + Environment.NewLine, evalRes.Stdout)

        writeFile directory "hot.fsx" "printfn \"%s\" (String.concat \"|\" fsi.CommandLineArgs)\n"
        let fileRes = context.Run([ "hot.fsx"; "x"; "y" ], timeoutMs = 60000, extraEnv = hotEnv)
        Assert.True(fileRes.ExitCode = 0, fileRes.Stderr)
        Assert.Equal("hot.fsx|x|y" + Environment.NewLine, fileRes.Stdout)

        // Exercise multi-read stdin on the Zig hot path (validates single serialized StdinWorker on Windows).
        let stdinScript =
            "let a = System.Console.ReadLine()\n"
            + "let b = System.Console.ReadLine()\n"
            + "printfn \"%s:%s\" a b\n"
        let stdinRes = context.Run([ "-e"; stdinScript ], stdin = "first\nsecond\n", timeoutMs = 60000, extraEnv = hotEnv)
        Assert.True(stdinRes.ExitCode = 0, stdinRes.Stderr)
        Assert.Equal("first:second" + Environment.NewLine, stdinRes.Stdout))

[<Fact>]
let ``default endpoint Zig hot-path connects to default daemon without FSION_PIPE or fallback`` () =
    let workingDirectory = createTempDir "zig-default-ep"
    let env =
        [ "FSION_PIPE", null
          "FSIOND_PATH", fsiondBinary
          "FSION_PRELUDE", null
          "FSION_CONFIG_DIR", Path.Combine(workingDirectory, ".fsion-config")
          "FSION_CACHE_DIR", Path.Combine(workingDirectory, ".fsion-cache") ]
    try
        // Warm up the default endpoint (computed identically by F# and Zig: fsion-<SID|uUID>-p6-<tfm>-<mvid8>)
        let warm = runProcess fsionBinary [ "warmup" ] workingDirectory env None 120000
        Assert.True(warm.ExitCode = 0, warm.Stderr)

        // Copy ONLY the Zig binary (no fsion-cli fallback next to it!) to prove the Zig shim
        // resolves the default endpoint and executes directly against the default daemon.
        let soloDir = Path.Combine(workingDirectory, "solo-zig")
        Directory.CreateDirectory soloDir |> ignore
        let soloBin = Path.Combine(soloDir, Path.GetFileName fsionBinary)
        File.Copy(fsionBinary, soloBin, true)

        let run = runProcess soloBin [ "-e"; "printfn \"DEFAULT_ZIG_OK\"" ] workingDirectory env None 60000
        Assert.True(run.ExitCode = 0, "solo Zig default-endpoint run failed: " + run.Stderr)
        Assert.Equal("DEFAULT_ZIG_OK" + Environment.NewLine, run.Stdout)
    finally
        runProcess fsionBinary [ "daemon"; "stop" ] workingDirectory env None 30000 |> ignore
        tryDeleteDirectory workingDirectory

[<Fact>]
let ``unicode --pipe endpoint and Windows drive-relative FSION_CONFIG_DIR preserve env parity`` () =
    let workingDirectory = createTempDir "unicode-pipe-env"
    let unicodePipe = "fsion-café-" + Guid.NewGuid().ToString("N").Substring(0, 8)
    let env =
        [ "FSION_PIPE", unicodePipe
          "FSIOND_PATH", fsiondBinary
          "FSION_PRELUDE", null
          "FSION_CONFIG_DIR", Path.Combine(workingDirectory, ".fsion-config")
          "FSION_CACHE_DIR", Path.Combine(workingDirectory, ".fsion-cache") ]
    try
        let run = runProcess fsionBinary [ "-e"; "printfn \"UNICODE_PIPE_OK\"" ] workingDirectory env None 120000
        Assert.True(run.ExitCode = 0, "unicode --pipe run failed: " + run.Stderr)
        Assert.Equal("UNICODE_PIPE_OK" + Environment.NewLine, run.Stdout)

        if OperatingSystem.IsWindows() then
            let root = Path.GetPathRoot workingDirectory
            if not (isNull root) && root.Length >= 2 && root.[1] = ':' then
                let driveRel = root.Substring(0, 2) + ".fsion-rel-env-check"
                let envCheck =
                    runProcess
                        fsionBinary
                        [ "--no-prelude"; "-e"; "System.Console.Write(System.Environment.GetEnvironmentVariable(\"FSION_CONFIG_DIR\"))" ]
                        workingDirectory
                        (env @ [ "FSION_CONFIG_DIR", driveRel ])
                        None
                        60000
                Assert.True(envCheck.ExitCode = 0, envCheck.Stderr)
                Assert.Equal(driveRel, envCheck.Stdout)
    finally
        runProcess fsionBinary [ "daemon"; "stop" ] workingDirectory env None 30000 |> ignore
        tryDeleteDirectory workingDirectory
