module Fsion.Harness.Tests.LocGuardTests

open System
open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

let private linesOf (count: int) : string =
    String.concat "\n" (List.init count (fun i -> sprintf "let v%d = %d" i i)) + "\n"

type LocGuardTests() =
    [<Fact>]
    member _.HandWrittenFileOverCapFailsWhileGeneratedAndVendoredFilesAreSkipped() =
        use temp = new TempDirectory()

        Support.writeText (Path.Combine(temp.Path, "src", "Oversized.fs")) (linesOf 1001)
        Support.writeText (Path.Combine(temp.Path, "src", "AtCap.fs")) (linesOf 1000)
        Support.writeText (Path.Combine(temp.Path, "src", "Auto.g.cs")) (linesOf 1200)
        Support.writeText (Path.Combine(temp.Path, "src", "Schema.generated.fs")) (linesOf 1200)
        Support.writeText (Path.Combine(temp.Path, "obj", "Debug", "Temp.fs")) (linesOf 1200)
        Support.writeText (Path.Combine(temp.Path, "bin", "Release", "Out.fs")) (linesOf 1200)
        Support.writeText (Path.Combine(temp.Path, "vendor", "Ported.zig")) (linesOf 1200)

        let binaryPath = Path.Combine(temp.Path, "src", "Binary.fs")
        Directory.CreateDirectory(Path.GetDirectoryName binaryPath) |> ignore
        File.WriteAllBytes(binaryPath, Array.append [| 0uy |] (Array.create 1200 (byte '\n')))

        let scanned, findings = LocGuard.scanDirectory temp.Path

        Assert.Equal(2, scanned)
        let finding = Assert.Single findings
        Assert.Equal("src/Oversized.fs", finding.Path)
        Assert.Equal(1001, finding.LineCount)

    [<Fact>]
    member _.EmptyFileListFailsClosed() =
        use temp = new TempDirectory()

        match LocGuard.scanFiles temp.Path [] with
        | Error err -> Assert.Contains("0 tracked files", err)
        | Ok _ -> failwith "expected empty file list to fail closed"

    [<Fact>]
    member _.RepositoryPassesLocGuard() =
        match LocGuard.scanRepository repositoryRoot with
        | Ok(scanned, findings) ->
            Assert.True(scanned > 0, "expected repository LOC scan to inspect source files")
            Assert.Empty findings
        | Error err -> failwith err
