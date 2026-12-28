// Copyright 2020-2026 Mykhailo Shevchuk & Contributors
//
// Licensed under the MIT license;
// you may not use this file except in compliance with the License.
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See LICENSE file in the project root for full license information.

namespace Serilog.Sinks.Grafana.Loki

open System
open System.Collections.Generic
open System.Net.Http
open System.Net.Http.Headers
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Serilog.Core
open Serilog.Debugging
open Serilog.Events
open Serilog.Formatting

/// IBatchedLogEventSink implementation.
/// Batching, queue management, back-pressure and retry are all delegated to
/// Serilog's native batching infrastructure (wired in LoggerConfigurationExtensions).
[<Sealed>]
type internal LokiSink(options: LokiSinkOptions) =

    // Pre-encoded structured-metadata key names (statics: encoded once per process).
    static let mTraceId = JsonEncodedText.Encode "TraceId"
    static let mSpanId = JsonEncodedText.Encode "SpanId"

    // ── Resolved dependencies ─────────────────────────────────────────────────

    let pushUri =
        // RFC 3986 §5.2.2: relative resolution strips everything right of the last '/'
        // in the base path. Ensure the base always ends with '/' so "loki/api/v1/push"
        // appends correctly even when the user omits the trailing slash on a path prefix.
        let raw = options.Uri
        let base' = Uri(if raw.EndsWith('/') then raw else raw + "/")
        Uri(base', "loki/api/v1/push")

    let textFormatter: ITextFormatter =
        match options.TextFormatter with
        | null ->
            let exFmt: ILokiExceptionFormatter =
                match options.ExceptionFormatter with
                | null -> LokiExceptionFormatter()
                | custom -> custom

            // The formatter only writes the JSON body, so it receives plain "write to body?"
            // flags; structured-metadata routing is handled separately in writeMetadata below.
            LokiJsonTextFormatter(
                exFmt,
                options.TraceIdMode = LokiFieldDestination.Body,
                options.SpanIdMode = LokiFieldDestination.Body
            )
        | custom -> custom

    let ownsClient = isNull options.HttpClient

    let httpClient: HttpClient =
        match options.HttpClient with
        | null ->
            let client =
                match options.HttpMessageHandler with
                | null -> new HttpClient()
                | handler -> new HttpClient(handler)

            // Apply Basic Auth only to a client we created.
            match options.Credentials with
            | null -> ()
            | creds when String.IsNullOrEmpty creds.Login -> ()
            | creds ->
                let token =
                    $"{creds.Login}:{creds.Password}"
                    |> Encoding.UTF8.GetBytes
                    |> Convert.ToBase64String

                client.DefaultRequestHeaders.Authorization <- AuthenticationHeaderValue("Basic", token)

            // Tenant is validated at configuration time (LoggerConfigurationExtensions);
            // the allowed charset is header-safe, so Add cannot throw here.
            if not (String.IsNullOrEmpty options.Tenant) then
                client.DefaultRequestHeaders.Add("X-Scope-OrgID", options.Tenant)

            client
        // Injected clients are pre-configured by the caller; the sink never mutates them.
        | injected -> injected

    // ── Label pipeline — precomputed once at construction ─────────────────────

    let globalLabels = buildGlobalLabelMap options.Labels

    let reservedKeys = buildReservedKeys globalLabels options.HandleLogLevelAsLabel

    let labelOf (event: LogEvent) =
        buildLabelSet globalLabels reservedKeys options.PropertiesAsLabels options.HandleLogLevelAsLabel event

    // Stream-identity comparer. The factory filters propertiesAsLabels to the names that actually
    // contribute a label (reserved keys removed, via the shared isReservedLabelKey), so grouping
    // can't drift from buildLabelSet's label output; labels themselves are still rendered per
    // stream head by labelOf.
    let labelComparer: IEqualityComparer<LogEvent> =
        LabelEqualityComparer.ForLabels(options.HandleLogLevelAsLabel, options.PropertiesAsLabels, reservedKeys)

    let traceIdAsMetadata =
        options.TraceIdMode = LokiFieldDestination.StructuredMetadata

    let spanIdAsMetadata = options.SpanIdMode = LokiFieldDestination.StructuredMetadata

    // Structured-metadata properties resolved once: distinct (a duplicate name would otherwise
    // emit a duplicate JSON key) with each sanitized key pre-encoded, so the per-event write does
    // no sanitizeLabelKey work or key re-encoding. The original name is kept for Properties lookup.
    let metadataProps: (string * JsonEncodedText)[] =
        options.PropertiesAsStructuredMetadata
        |> Array.distinct
        |> Array.map (fun propName -> propName, JsonEncodedText.Encode(sanitizeLabelKey propName))

    // Writes the optional per-line structured-metadata object (the 3rd "values" element) straight
    // into the writer, opening it lazily so an event with no metadata still emits a 2-element
    // [ ts, body ] entry — no intermediate Map. `started` is a plain local (nothing captures it),
    // so this allocates nothing per event when no metadata applies. Metadata values are always
    // rendered as strings (Loki's push API accepts only string metadata values), unlike body
    // values which are typed via LokiJsonTextFormatter.writeValue.
    let writeMetadata (writer: Utf8JsonWriter) (event: LogEvent) =
        let mutable started = false

        if traceIdAsMetadata && event.TraceId.HasValue then
            writer.WriteStartObject()
            started <- true
            writer.WriteString(mTraceId, event.TraceId.Value.ToHexString())

        if spanIdAsMetadata && event.SpanId.HasValue then
            if not started then
                writer.WriteStartObject()
                started <- true

            writer.WriteString(mSpanId, event.SpanId.Value.ToHexString())

        for propName, key in metadataProps do
            match event.Properties.TryGetValue propName with
            | true, value ->
                if not started then
                    writer.WriteStartObject()
                    started <- true

                writer.WriteString(key, renderLabelValue value)
            | _ -> ()

        if started then
            writer.WriteEndObject()

    // ── Reusable per-tick buffers ─────────────────────────────────────────────
    // Buffers and writers reused across batches (see SerializationBuffers). Owned by the sink and
    // used serially across EmitBatchAsync, so a single shared instance is safe.
    let buffers = new SerializationBuffers()

    // ── IBatchedLogEventSink ──────────────────────────────────────────────────

    interface IBatchedLogEventSink with

        member _.EmitBatchAsync(batch: IReadOnlyCollection<LogEvent>) =
            task {
                buffers.Main.Clear()
                buffers.Body.Clear()

                try
                    Serialization.serialize textFormatter labelComparer labelOf writeMetadata buffers batch
                with ex ->
                    SelfLog.WriteLine(
                        "Serilog.Sinks.GrafanaLoki: serialization failed for batch of {0} events: {1}",
                        batch.Count,
                        ex
                    )

                    // reraise() is not legal inside task { }; ExceptionDispatchInfo preserves the original stack trace.
                    ExceptionDispatchInfo.Capture(ex).Throw()

                use content = new LokiPushContent(buffers.Main)
                use! response = httpClient.PostAsync(pushUri, content)

                if not response.IsSuccessStatusCode then
                    let! body = response.Content.ReadAsStringAsync()

                    SelfLog.WriteLine(
                        "Serilog.Sinks.GrafanaLoki: received {0} from Loki; body: {1}",
                        response.StatusCode,
                        body
                    )

                    response.EnsureSuccessStatusCode() |> ignore
            }

        member _.OnEmptyBatchAsync() = Task.CompletedTask

    interface IDisposable with
        member _.Dispose() =
            if ownsClient then
                httpClient.Dispose()

            (buffers :> IDisposable).Dispose()