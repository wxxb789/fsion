module Fsion.Harness.Tests.LineEndingsTests

open System
open System.IO
open System.Text
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

let private lfTracked = "i/lf    w/lf    attr/text=auto eol=lf \tsrc/Program.fs"

type TrackedEolTests() =
    [<Fact>]
    member _.LfAndNoneEntriesPass() =
        let lines = [ lfTracked; "i/none  w/none  attr/text=auto eol=lf \tdocs/goals/archive/.gitkeep" ]
        Assert.Empty(LineEndings.trackedEolProblems lines)

    [<Theory>]
    [<InlineData("i/crlf   w/crlf   attr/text=auto eol=lf \tsrc/Program.fs")>]
    [<InlineData("i/mixed  w/mixed  attr/text=auto eol=lf \tsrc/Program.fs")>]
    [<InlineData("i/lf     w/crlf   attr/text=auto eol=lf \tsrc/Program.fs")>]
    member _.CrlfAndMixedEntriesFail(line: string) =
        Assert.Equal<string list>([ line ], LineEndings.trackedEolProblems [ lfTracked; line ])

    [<Fact>]
    member _.TheRepositoryWorkingTreeReportsOnlyLfEndings() =
        let result = Support.run repositoryRoot "git" [ "ls-files"; "--eol" ]
        Assert.True(result.ExitCode = 0, "git ls-files --eol failed: " + result.Stderr)
        let lines = Output.nonEmptyLines result.Stdout
        Assert.NotEmpty lines
        Assert.Empty(LineEndings.trackedEolProblems lines)

type TextFileCrTests() =
    [<Fact>]
    member _.CrBytesInTextFilesAreReported() =
        use temp = new TempDirectory()
        File.WriteAllText(Path.Combine(temp.Path, "bad.fs"), "let x = 1\r\n", UTF8Encoding(false))
        File.WriteAllText(Path.Combine(temp.Path, "good.fs"), "let x = 1\n", UTF8Encoding(false))
        File.WriteAllBytes(Path.Combine(temp.Path, "blob.dll"), [| 0uy; 13uy; 10uy |])

        Assert.Equal<string list>(
            [ "bad.fs" ],
            LineEndings.crTextFiles temp.Path [ "bad.fs"; "good.fs"; "blob.dll"; "missing.fs" ]
        )

    [<Fact>]
    member _.CleanTreeHasNoProblems() =
        use temp = new TempDirectory()
        File.WriteAllText(Path.Combine(temp.Path, "good.fs"), "let x = 1\n", UTF8Encoding(false))
        Assert.Empty(LineEndings.crTextFiles temp.Path [ "good.fs" ])
