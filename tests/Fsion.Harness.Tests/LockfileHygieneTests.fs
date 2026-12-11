module Fsion.Harness.Tests.LockfileHygieneTests

open System.IO
open Xunit
open Fsion.Harness
open Fsion.Harness.Tests.Support

type LockfileHygieneTests() =
    [<Theory>]
    [<InlineData("https://pkgs.dev.azure.com/org/_packaging/feed/nuget/v3/index.json")>]
    [<InlineData("https://artifacts.dev.azure.com/org/feed")>]
    [<InlineData("https://dev.azure.com/org/proj/_packaging/feed/npm/registry/")>]
    [<InlineData("https://corp.visualstudio.com/_packaging/feed/nuget/v3/index.json")>]
    [<InlineData("https://feed.microsoft.io/nuget/v3/index.json")>]
    [<InlineData("https://internal.packagefeedproxy.corp/simple/")>]
    member _.CorporateMirrorsInLockfilesAreRejected(url: string) =
        let content = sprintf "{\"resolved\": \"%s\"}\n" url
        let findings = LockfileHygiene.scanContent "packages.lock.json" content
        Assert.NotEmpty findings
        Assert.True(findings |> List.exists (fun f -> f.Contains "corporate mirror host"))

    [<Fact>]
    member _.LegacySha1IntegrityInLockfilesIsRejected() =
        let content = "\"integrity\": \"sha1-2jmj7l5rSw0yVb/vlWAYkK/YBwk=\"\n"
        let findings = LockfileHygiene.scanContent "package-lock.json" content
        Assert.True(findings |> List.exists (fun f -> f.Contains "legacy SHA-1 integrity"))

    [<Fact>]
    member _.NonPublicRegistryUrlInLockfileIsRejected() =
        let content = "resolved: \"https://artifactory.internal.example/npm/pkg.tgz\"\n"
        let findings = LockfileHygiene.scanContent "pnpm-lock.yaml" content
        Assert.True(findings |> List.exists (fun f -> f.Contains "non-public registry URL"))

    [<Fact>]
    member _.PublicNugetConfigPassesAndCorporateNugetConfigFails() =
        let publicConfig =
            "<configuration><packageSources><clear /><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>"

        Assert.Empty(LockfileHygiene.scanContent "NuGet.config" publicConfig)

        let privateConfig =
            "<configuration><packageSources><add key=\"corp\" value=\"https://pkgs.dev.azure.com/acme/_packaging/internal/nuget/v3/index.json\" /></packageSources></configuration>"

        let findings = LockfileHygiene.scanContent "NuGet.config" privateConfig
        Assert.True(findings |> List.exists (fun f -> f.Contains "corporate mirror host"))
        Assert.True(findings |> List.exists (fun f -> f.Contains "non-public NuGet package source"))

        let customMirrorConfig =
            "<configuration><packageSources><add key=\"mirror\" value=\"https://nexus.internal.local/repository/nuget/index.json\" /></packageSources></configuration>"

        let mirrorFindings = LockfileHygiene.scanContent "NuGet.config" customMirrorConfig
        Assert.True(mirrorFindings |> List.exists (fun f -> f.Contains "non-public NuGet package source"))

    [<Fact>]
    member _.EmptyFileListFailsClosed() =
        use temp = new TempDirectory()

        match LockfileHygiene.scanFiles temp.Path [] with
        | Error err -> Assert.Contains("0 tracked files", err)
        | Ok _ -> failwith "expected empty file list to fail closed"

    [<Fact>]
    member _.RepositoryPassesLockfileHygiene() =
        match LockfileHygiene.scanRepository repositoryRoot with
        | Ok(_, findings) -> Assert.Empty findings
        | Error err -> failwith err
