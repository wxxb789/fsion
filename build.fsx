#!/usr/bin/env -S dotnet fsi

// Thin dispatcher: FSI owns no behavior, .harness/ modules own every command.
#load ".harness/Output.fs"
#load ".harness/MsBuild.fs"
#load ".harness/Proc.fs"
#load ".harness/Repo.fs"
#load ".harness/Host.fs"
#load ".harness/Client.fs"
#load ".harness/LineEndings.fs"
#load ".harness/Test.fs"
#load ".harness/Gate.fs"
#load ".harness/Package.fs"
#load ".harness/Cli.fs"

open System
open Fsion.Harness

let code =
    try
        Cli.main (fsi.CommandLineArgs |> Array.skip 1)
    with ex ->
        Console.Error.WriteLine()
        Console.Error.WriteLine("BUILD FAILED: " + ex.Message)
        1

exit code
