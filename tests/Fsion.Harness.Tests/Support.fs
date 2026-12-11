module Fsion.Harness.Tests.Support

open System
open System.IO
open System.Runtime.InteropServices
open System.Text
open Fsion.Harness

let repositoryRoot: string = Repo.repoRoot ()

let assertSamePath (expected: string) (actual: string) : unit =
    let normalize (path: string) =
        let full = Repo.canonicalPath path
        if OperatingSystem.IsWindows() then full.ToLowerInvariant() else full

    if normalize expected <> normalize actual then
        failwithf "expected path '%s', got '%s'" expected actual

[<DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)>]
extern uint32 GetShortPathNameW(string longPath, StringBuilder shortPath, uint32 bufferLength)

/// The Windows 8.3 form of a path; the input when the volume has no short names.
let shortPath (path: string) : string =
    if not (OperatingSystem.IsWindows()) then
        path
    else
        try
            let buffer = StringBuilder(1024)
            let length = GetShortPathNameW(path, buffer, uint32 buffer.Capacity)

            if length = 0u then
                path
            elif int length < buffer.Capacity then
                buffer.ToString()
            else
                let exact = StringBuilder(int length + 1)
                let exactLength = GetShortPathNameW(path, exact, uint32 exact.Capacity)
                if exactLength > 0u then exact.ToString() else path
        with _ ->
            path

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
