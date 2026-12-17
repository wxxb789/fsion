module Fsion.Tests.RuntimeGuardsTests

open Xunit
open Fsiond.RuntimeGuards

[<Fact>]
let ``FCS reflection canary resolves every private handle used by diagnostics and check`` () =
    let failures = reflectionCanaryFailures ()
    Assert.True(failures.IsEmpty, "FCS reflection canary failures: " + System.String.Join(", ", failures))
    assertReflectionCanary ()
