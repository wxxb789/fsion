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
    [<InlineData("https://ms-feed.corp.example/nuget/v3/index.json")>]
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
    member _.NugetConfigMissingClearEmptySourceAndLocalSourceAreRejected() =
        let missingClear =
            "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>"

        let missingClearFindings = LockfileHygiene.scanContent "NuGet.config" missingClear
        Assert.True(missingClearFindings |> List.exists (fun f -> f.Contains "missing <clear />"))

        let clearOnly =
            "<configuration><packageSources><clear /></packageSources></configuration>"

        let clearOnlyFindings = LockfileHygiene.scanContent "NuGet.config" clearOnly
        Assert.True(clearOnlyFindings |> List.exists (fun f -> f.Contains "no active public NuGet source"))

        let localSource =
            "<configuration><packageSources><clear /><add key=\"local\" value=\"./local-feed\" /></packageSources></configuration>"

        let localFindings = LockfileHygiene.scanContent "NuGet.config" localSource
        Assert.True(localFindings |> List.exists (fun f -> f.Contains "non-public local/UNC NuGet package source"))

        let httpNuget =
            "<configuration><packageSources><clear /><add key=\"nuget\" value=\"http://api.nuget.org/v3/index.json\" /></packageSources></configuration>"

        let httpFindings = LockfileHygiene.scanContent "NuGet.config" httpNuget
        Assert.True(httpFindings |> List.exists (fun f -> f.Contains "insecure HTTP NuGet package source"))

    [<Fact>]
    member _.NonNugetManifestNonPublicRegistryAndSha1AreRejected() =
        let npmrc = "registry=https://artifactory.internal.example/npm/\n"
        let npmFindings = LockfileHygiene.scanContent ".npmrc" npmrc
        Assert.True(npmFindings |> List.exists (fun f -> f.Contains "non-public registry URL"))

        let pyproject = "[[tool.uv.index]]\nurl = \"https://pypi.internal.example/simple\"\n"
        let pyFindings = LockfileHygiene.scanContent "pyproject.toml" pyproject
        Assert.True(pyFindings |> List.exists (fun f -> f.Contains "non-public registry URL"))

        let reqs = "--index-url https://mirror.corp.local/simple\nrequests==2.32.0 --hash=sha1-2jmj7l5rSw0yVb/vlWAYkK/YBwk=\n"
        let reqFindings = LockfileHygiene.scanContent "requirements.txt" reqs
        Assert.True(reqFindings |> List.exists (fun f -> f.Contains "non-public registry URL"))
        Assert.True(reqFindings |> List.exists (fun f -> f.Contains "legacy SHA-1 integrity"))

        let cleanPackageJson = "{\"name\":\"demo\",\"homepage\":\"https://example.org/docs\"}\n"
        Assert.Empty(LockfileHygiene.scanContent "package.json" cleanPackageJson)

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
