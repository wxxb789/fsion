module Fsion.Tests.ProtocolStatusTests

open System
open System.IO
open System.Text
open Xunit
open Fsion.Protocol

let private payload (build: BinaryWriter -> unit) : byte[] =
    use stream = new MemoryStream()
    use writer = new BinaryWriter(stream, UTF8Encoding(false), true)
    build writer
    writer.Flush()
    stream.ToArray()

[<Fact>]
let ``status warm extension is v8-only and legacy frames fall back to pool size`` () =
    let status =
        { Pid = 42
          Endpoint = "endpoint"
          UptimeMs = 1L
          IdleMs = 2L
          Executed = 3
          Warm = true
          ProtocolVersion = ProtocolVersion
          TargetFramework = "net10.0"
          BuildFingerprint = "p8-test"
          PoolSize = 4
          IdleTtlMinutes = 30.0
          SessionTtlMinutes = 15.0
          GenerationId = "generation"
          WarmTarget = 1
          WarmMax = 3 }

    let payloadFor (version: int) =
        use stream = new MemoryStream()
        sendResponseWithVersion version stream (Status status)
        stream.Position <- 0L
        (tryReceiveFrame stream).Value

    let v7Payload = payloadFor 7
    let v8Payload = payloadFor 8
    Assert.Equal(v7Payload.Length + 8, v8Payload.Length)

    let assertFallback expectedProtocol responsePayload =
        match parseResponse responsePayload with
        | Status decoded ->
            Assert.Equal(expectedProtocol, decoded.ProtocolVersion)
            Assert.Equal(4, decoded.PoolSize)
            Assert.Equal(4, decoded.WarmTarget)
            Assert.Equal(4, decoded.WarmMax)
        | other -> failwithf "unexpected response %A" other

    assertFallback 8 v7Payload

    let legacyFrame =
        payload (fun writer ->
            writer.Write 7
            writer.Write 12uy
            writer.Write 42
            writer.Write "endpoint"
            writer.Write 1L
            writer.Write 2L
            writer.Write 3
            writer.Write 1uy
            writer.Write 7
            writer.Write "net10.0"
            writer.Write "p8-test"
            writer.Write 4
            writer.Write 30.0
            writer.Write 15.0
            writer.Write "generation")

    assertFallback 7 legacyFrame

    match parseResponse v8Payload with
    | Status decoded ->
        Assert.Equal(1, decoded.WarmTarget)
        Assert.Equal(3, decoded.WarmMax)
    | other -> failwithf "unexpected response %A" other
