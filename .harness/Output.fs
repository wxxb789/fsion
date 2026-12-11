namespace Fsion.Harness

module Output =

    open System

    /// Split child output into non-empty lines, folding CRLF and lone CR.
    let nonEmptyLines (text: string) : string array =
        text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)

    /// stdout and stderr joined for a failure message, with stderr last.
    let combined (stdout: string) (stderr: string) : string =
        match stdout.TrimEnd(), stderr.TrimEnd() with
        | "", err -> err
        | out, "" -> out
        | out, err -> out + Environment.NewLine + err
