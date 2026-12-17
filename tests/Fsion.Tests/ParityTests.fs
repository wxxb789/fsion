module Fsion.Tests.ParityTests

open System
open System.IO
open Xunit
open Fsion.Tests.TestInfra

let private preview (text: string) =
    if text.Length <= 2000 then
        text
    else
        text.Substring(0, 1000) + "\n...\n" + text.Substring(text.Length - 1000)

let private assertSameOutput (expected: ProcessResult) (actual: ProcessResult) =
    if expected.ExitCode <> actual.ExitCode then
        failwithf
            "exit code mismatch: expected %d, actual %d\nfsion stderr:\n%s\nfsion stdout tail:\n%s"
            expected.ExitCode
            actual.ExitCode
            (preview actual.Stderr)
            (preview actual.Stdout)

    Assert.Equal(expected.Stdout, actual.Stdout)
    Assert.Equal(expected.Stderr, actual.Stderr)

let private contextScript =
    "printfn \"OUT1\"\n"
    + "eprintfn \"ERR1\"\n"
    + "printfn \"args=%A\" fsi.CommandLineArgs\n"
    + "printfn \"src=%s\" __SOURCE_DIRECTORY__\n"
    + "printfn \"cwd=%s\" (System.IO.Directory.GetCurrentDirectory())\n"

[<Fact>]
let ``file mode matches dotnet fsi byte for byte`` () =
    withContext "parity-file" (fun context directory ->
        writeFile directory "probe.fsx" contextScript
        let expected = runFsi directory [ "probe.fsx"; "one"; "two words" ] None
        let actual = context.Run [ "probe.fsx"; "one"; "two words" ]
        assertSameOutput expected actual

        let multiScript =
            "let ``a;;b`` = 41\n"
            + "let interp = $\"x{1}y{2}z\"\n"
            + "#if FOO\n"
            + "let skipped = 1\n"
            + ";;\n"
            + "#endif\n"
            + "#if INTERACTIVE\n"
            + "let insideActive = 10;;\n"
            + "printfn \"active=%d|%s\" insideActive interp\n"
            + "#endif\n"
            + "let full = System.IO.Path.Combine(__SOURCE_DIRECTORY__, __SOURCE_FILE__)\n"
            + "eprintfn \"%s(\" full;;;\n"
            + ";\n"
            + "printfn \"after-semi=%d\" (``a;;b`` + 1);;\n"
            + "exit 7\n"

        writeFile directory "multi.fsx" multiScript
        let expectedMulti = runFsi directory [ "multi.fsx" ] None
        let actualMulti = context.Run [ "multi.fsx" ]
        assertSameOutput expectedMulti actualMulti

        let straySemiZero = "printfn \"a\";;; printfn \"b\"\n"
        writeFile directory "stray0.fsx" straySemiZero
        let expectedStray = runFsi directory [ "stray0.fsx" ] None
        let actualStray = context.Run [ "stray0.fsx" ]
        assertSameOutput expectedStray actualStray

        let sameLineErrScript = "printfn \"a\";; let y : int = \"nope\"\n"
        writeFile directory "sameline.fsx" sameLineErrScript
        let expectedSame = runFsi directory [ "sameline.fsx" ] None
        let actualSame = context.Run [ "sameline.fsx" ]
        assertSameOutput expectedSame actualSame)

[<Fact>]
let ``file mode passes quoting-sensitive arguments like dotnet fsi`` () =
    withContext "parity-file-args" (fun context directory ->
        writeFile directory "probe.fsx" contextScript
        let arguments = [ "probe.fsx"; "a\"b"; "c\\d\\"; "x\\\"y"; "tail\\"; "\"\"" ]
        let expected = runFsi directory arguments None
        let actual = context.Run arguments
        assertSameOutput expected actual)

[<Fact>]
let ``file mode in a subdirectory matches dotnet fsi and resolves nested loads`` () =
    withContext "parity-subdir" (fun context directory ->
        writeFile directory "sub/inner.fsx" "let innerValue = 41\nprintfn \"inner loaded\"\n"
        writeFile directory "sub/outer.fsx" ("#load \"inner.fsx\"\n" + contextScript)
        let expected = runFsi directory [ "sub/outer.fsx" ] None
        let actual = context.Run [ "sub/outer.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``eval mode matches the same code evaluated as a script file`` () =
    withContext "parity-eval" (fun context directory ->
        writeFile directory "eval.fsx" contextScript
        let expected = runFsi directory [ "eval.fsx" ] None
        let actual = context.Run [ "-e"; contextScript ]
        assertSameOutput expected actual)

[<Fact>]
let ``stdin mode matches the same code evaluated as a script file`` () =
    withContext "parity-stdin" (fun context directory ->
        writeFile directory "stdin.fsx" contextScript
        let expected = runFsi directory [ "stdin.fsx" ] None
        let actual = context.Run([], stdin = contextScript)
        assertSameOutput expected actual)

[<Fact>]
let ``stdin mode strips a UTF-8 BOM like the same file run by dotnet fsi`` () =
    withContext "parity-stdin-bom" (fun context directory ->
        let content = "\uFEFF" + contextScript
        writeFile directory "stdin.fsx" content
        let expected = runFsi directory [ "stdin.fsx" ] None
        let actual = context.Run([], stdin = content)
        assertSameOutput expected actual)

[<Fact>]
let ``syntax errors match dotnet fsi diagnostics and exit code`` () =
    withContext "parity-syntax" (fun context directory ->
        writeFile directory "syntaxerr.fsx" "let x =\nprintfn \"unreachable\"\n"
        let expected = runFsi directory [ "syntaxerr.fsx" ] None
        let actual = context.Run [ "syntaxerr.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``type errors match dotnet fsi diagnostics and exit code`` () =
    withContext "parity-type" (fun context directory ->
        writeFile directory "typeerr.fsx" "let x : int = \"nope\"\nprintfn \"after\"\n"
        let expected = runFsi directory [ "typeerr.fsx" ] None
        let actual = context.Run [ "typeerr.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``missing script files match dotnet fsi diagnostics and exit code`` () =
    withContext "parity-missing" (fun context directory ->
        writeFile directory "present.fsx" "printfn \"present\"\n"
        let warm = context.Run [ "present.fsx" ]
        Assert.Equal(0, warm.ExitCode)

        for missing in [ "missing.fsx"; "missing_dir/missing.fsx" ] do
            let expected = runFsi directory [ missing ] None
            let actual = context.Run [ missing ]
            assertSameOutput expected actual

        let after = context.Run [ "present.fsx" ]
        Assert.Equal(0, after.ExitCode)
        Assert.Equal("present" + Environment.NewLine, after.Stdout))

[<Fact>]
let ``eval type errors match the script-file diagnostics`` () =
    withContext "parity-eval-type" (fun context directory ->
        let code = "let x : int = \"nope\"\n"
        writeFile directory "eval.fsx" code
        let expected = runFsi directory [ "eval.fsx" ] None
        let actual = context.Run [ "-e"; code ]
        assertSameOutput expected actual)

[<Fact>]
let ``exit inside a file script returns its code with flushed output`` () =
    withContext "parity-exit-file" (fun context directory ->
        writeFile directory "exit42.fsx" "printfn \"before\"\neprintfn \"errbefore\"\nexit 42\nprintfn \"after\"\n"
        let expected = runFsi directory [ "exit42.fsx" ] None
        let actual = context.Run [ "exit42.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``exit at the end of a file script returns its code`` () =
    withContext "parity-exit-last" (fun context directory ->
        writeFile directory "exitlast.fsx" "printfn \"before\"\nexit 9\n"
        let expected = runFsi directory [ "exitlast.fsx" ] None
        let actual = context.Run [ "exitlast.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``exit in eval mode returns its code`` () =
    withContext "parity-exit-eval" (fun context directory ->
        let code = "printfn \"pre\"\nexit 7\n"
        writeFile directory "eval.fsx" code
        let expected = runFsi directory [ "eval.fsx" ] None
        let actual = context.Run [ "-e"; code ]
        assertSameOutput expected actual)

[<Fact>]
let ``negative exit returns its code without leaking the internal marker`` () =
    withContext "parity-exit-negative" (fun context directory ->
        let code = "printfn \"pre\"\nexit (-1)\n"
        writeFile directory "eval.fsx" code
        let expected = runFsi directory [ "eval.fsx" ] None
        let actual = context.Run [ "-e"; code ]
        assertSameOutput expected actual
        Assert.DoesNotContain("@@FSION-EXIT", actual.Stderr))

[<Fact>]
let ``uncaught runtime exceptions match dotnet fsi after normalizing generated frames`` () =
    withContext "parity-runtime" (fun context directory ->
        writeFile directory "boom.fsx" "printfn \"before\"\ndo failwith \"boom\"\n"
        let expected = runFsi directory [ "boom.fsx" ] None
        let actual = context.Run [ "boom.fsx" ]
        Assert.Equal(expected.ExitCode, actual.ExitCode)
        Assert.Equal(expected.Stdout, actual.Stdout)
        Assert.Equal(normalizeGeneratedNames expected.Stderr, normalizeGeneratedNames actual.Stderr))

[<Fact>]
let ``large output passes through unchanged`` () =
    withContext "parity-large" (fun context directory ->
        writeFile
            directory
            "large.fsx"
            "for i in 1 .. 4000 do\n    printfn \"line-%d-%s\" i (String.replicate 40 \"x\")\n"

        let expected = runFsi directory [ "large.fsx" ] None
        let actual = context.Run [ "large.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``unicode output matches dotnet fsi`` () =
    withContext "parity-unicode" (fun context directory ->
        writeFile directory "unicode.fsx" "printfn \"h\u00e9llo \u4e16\u754c \u00fcn\u00efcode\"\n"
        let expected = runFsi directory [ "unicode.fsx" ] None
        let actual = context.Run [ "unicode.fsx" ]
        assertSameOutput expected actual)

[<Fact>]
let ``indented scripts with col-0 comments and string interiors match dotnet fsi`` () =
    withContext "parity-indented" (fun context directory ->
        writeFile directory "indented_comment.fsx" "// header\n    let x = 42\n    printfn \"%d\" x\n"
        let expectedComment = runFsi directory [ "indented_comment.fsx" ] None
        let actualComment = context.Run [ "indented_comment.fsx" ]
        assertSameOutput expectedComment actualComment

        writeFile
            directory
            "indented_triple.fsx"
            "    let text = \"\"\"\ncol-0 interior line\n\"\"\"\n    printfn \"len=%d trim=%s\" text.Length (text.Trim())\n"

        let expectedTriple = runFsi directory [ "indented_triple.fsx" ] None
        let actualTriple = context.Run [ "indented_triple.fsx" ]
        assertSameOutput expectedTriple actualTriple

        writeFile directory "trailing_exit.fsx" "printfn \"before\"\nexit 42\n"
        let expectedExit = runFsi directory [ "trailing_exit.fsx" ] None
        let actualExit = context.Run [ "trailing_exit.fsx" ]
        assertSameOutput expectedExit actualExit

        writeFile directory "bare_failwith.fsx" "printfn \"before\"\nfailwith \"boom\"\n"
        let expectedFailwith = runFsi directory [ "bare_failwith.fsx" ] None
        let actualFailwith = context.Run [ "bare_failwith.fsx" ]
        assertSameOutput expectedFailwith actualFailwith)

[<Fact>]
let ``an indented user prelude with col-0 string interiors evaluates like the flat prelude`` () =
    withContext "parity-indented-prelude" (fun context directory ->
        let flatPrelude =
            String.concat
                "\n"
                [ "let indentedPreludeGreeting = \"\"\""
                  "col-0 prelude interior"
                  "\"\"\""
                  "let indentedPreludeHello () = \"hello-\" + indentedPreludeGreeting.Trim()"
                  "ignore (indentedPreludeHello())" ]

        let indentedPrelude =
            String.concat
                "\n"
                [ "// prelude header"
                  "    let indentedPreludeGreeting = \"\"\""
                  "col-0 prelude interior"
                  "\"\"\""
                  "    let indentedPreludeHello () = \"hello-\" + indentedPreludeGreeting.Trim()"
                  "    ignore (indentedPreludeHello())" ]

        writeFile directory "flat-prelude.fsx" (flatPrelude + "\n")
        writeFile directory "indented-prelude.fsx" (indentedPrelude + "\n")

        let code = "printfn \"%s|%d\" (indentedPreludeHello()) (indentedPreludeGreeting.Trim().Length)"
        writeFile directory "oracle.fsx" (flatPrelude + "\n" + code + "\n")

        let expected = runFsi directory [ "oracle.fsx" ] None

        let indented =
            context.Run(
                [ "--prelude"; Path.Combine(directory, "indented-prelude.fsx"); "-e"; code ],
                timeoutMs = 120000
            )

        assertSameOutput expected indented

        let flat =
            context.Run(
                [ "--prelude"; Path.Combine(directory, "flat-prelude.fsx"); "-e"; code ],
                timeoutMs = 120000
            )

        assertSameOutput expected flat)
