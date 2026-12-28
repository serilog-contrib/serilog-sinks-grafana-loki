module Serilog.Sinks.Grafana.Loki.Tests.ExtensionDefaultsTests

open System.Reflection
open Serilog.Sinks.Grafana.Loki
open Swensen.Unquote
open Xunit

// Guards against drift: the GrafanaLoki extension-method literal defaults and
// LokiSinkOptions.Defaults are maintained by hand (two places) and must agree.
// period/retryTimeLimit default to null (-> Defaults at runtime) so they are not
// checked here; they are covered end-to-end by AppSettingsBindingTests.
let private parameters =
    typeof<LoggerConfigurationLokiExtensions>.GetMethod("GrafanaLoki").GetParameters()
    |> Array.map (fun p -> p.Name, p)
    |> dict

let private defaultOf (name: string) = parameters.[name].DefaultValue

[<Fact>]
let ``GrafanaLoki literal defaults match LokiSinkOptions.Defaults`` () =
    let d = LokiSinkOptions.Defaults
    test <@ unbox<int>(defaultOf "batchSizeLimit") = d.BatchSizeLimit @>
    test <@ unbox<int>(defaultOf "queueLimit") = d.QueueLimit @>
    test <@ unbox<bool>(defaultOf "handleLogLevelAsLabel") = d.HandleLogLevelAsLabel @>
    test <@ unbox<LokiFieldDestination>(defaultOf "traceIdMode") = d.TraceIdMode @>
    test <@ unbox<LokiFieldDestination>(defaultOf "spanIdMode") = d.SpanIdMode @>
    test <@ unbox<bool>(defaultOf "eagerlyEmitFirstEvent") = d.EagerlyEmitFirstEvent @>

[<Fact>]
let ``GrafanaLoki parameters accept null exactly when they are optional`` () =
    // Read the way the C# compiler does: these annotations drive its null warnings.
    let context = NullabilityInfoContext()

    let mismatched =
        parameters.Values
        |> Seq.filter (fun p -> not p.ParameterType.IsValueType)
        |> Seq.filter (fun p ->
            let expected =
                if p.IsOptional then
                    NullabilityState.Nullable
                else
                    NullabilityState.NotNull

            context.Create(p).WriteState <> expected)
        |> Seq.map _.Name
        |> List.ofSeq

    test <@ mismatched = [] @>