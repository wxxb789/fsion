module Fsion.Harness.Tests.Support

open System
open System.IO
open System.Text
open Fsion.Harness

let repositoryRoot: string = Repo.repoRoot ()

let assertSamePath (expected: string) (actual: string) : unit =
    let normalize (path: string) =
        let full = Path.GetFullPath path
        if OperatingSystem.IsWindows() then full.ToLowerInvariant() else full

    if normalize expected <> normalize actual then
        failwithf "expected path '%s', got '%s'" expected actual

let run (workingDirectory: string) (executable: string) (arguments: string list) : Proc.ProcessResult =
    Proc.runCapture workingDirectory [] (Some(TimeSpan.FromSeconds 180.0)) executable arguments

/// A disposable directory outside the repository.
type TempDirectory() =
    let path =
        Path.Combine(Path.GetTempPath(), "fsion-harness-" + Guid.NewGuid().ToString("N"))

    do Directory.CreateDirectory path |> ignore

    member _.Path = path

    interface IDisposable with
        member _.Dispose() =
            try
                if Directory.Exists path then
                    Directory.Delete(path, true)
            with _ ->
                ()

let writeText (path: string) (text: string) : unit =
    let parent = Path.GetDirectoryName path
    if not (String.IsNullOrEmpty parent) then
        Directory.CreateDirectory parent |> ignore

    File.WriteAllText(path, text, UTF8Encoding(false))
