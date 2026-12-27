---
title: Correlation
order: 100
---

# Correlation

Search production logs by the W3C trace id. Keep a caller's correlation id only when they sent one and the value is safe to store.

## TraceId is the primary id

ASP.NET Core starts an `Activity` for each request. The activity's trace id is a 32-character hex string. If the caller sent a `traceparent` header, that trace id is continued. If they did not, the host generates one. Serilog copies the current activity onto the log event, so a text template can print `{TraceId}` and `{SpanId}`, and compact JSON writes them as `@tr` and `@sp`.

That is the id to put in the problem document, return on `X-Trace-Id`, and hand to the worker. It already joins the log line to the trace, and `HttpClient` propagates it on a real socket as `traceparent`. A second random id does not.

[SerilogTracing](/building-a-saas/logging/tracing) turns those activities into spans through the same logger: the ASP.NET Core request becomes the root span, and `HttpClient`, EF Core, SQL Server, and custom `ActivitySource` spans become its children. The ids do not change. Keep `TraceId` as the primary id; the request span and the log lines inside it share it.

## The optional correlation header

Some gateways and older clients send `X-Correlation-ID` and expect it back. Accept it when it is 1 to 64 characters from `A-Z`, `a-z`, `0-9`, `.`, `_`, and `-`. Push that value as `CorrelationId` with `LogContext.PushProperty`, and echo the same value on the response. Store it beside `TraceId`. Do not replace the trace id with it.

If the header is missing, do not invent a second identifier. The response already carries `X-Trace-Id`. A timer that starts work with no inbound request is the exception: generate an id there, and also start an `Activity`, so the job still has a trace id. That case is on the [background work](/building-a-saas/logging/background-work) page.

Kestrel rejects a header value that contains a newline before the app runs. The app check is the next gate: a value that is merely too long, or full of punctuation, is ignored rather than copied into the log or reflected onto the response. Reflecting an unchecked header is how a log line and a response header get forged.

The middleware sits outside request logging so the properties are still on the context when the completion line is written. `FromLogContext` has to be enabled or the push is invisible. When the completion event is a SerilogTracing request span, also set `Activity.Current?.SetTag("CorrelationId", correlationId)`; `LogContext` scopes inside the request are unwound before the span is written from the stop event, while activity tags stay on the span.

Save the sample as `logging-correlation.cs` and run `dotnet run logging-correlation.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Text.Json.Serialization;
using Serilog;
using Serilog.Context;
using Serilog.Events;

// TraceId from the current activity is the id support searches for.
// X-Correlation-ID is accepted only when the caller already has one and the value is safe.
// Save as logging-correlation.cs and run: dotnet run logging-correlation.cs

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}{Exception}")
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}{Exception}"));

    var app = builder.Build();
    app.Use(CorrelationMiddleware);
    app.UseSerilogRequestLogging();

    app.MapGet("/invoices/{invoiceId}", (string invoiceId, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Loaded invoice {InvoiceId}", invoiceId);
        return Results.Ok(new InvoiceTrace(invoiceId, Activity.Current?.TraceId.ToString()));
    });

    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Billing API terminated during startup");
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static async Task CorrelationMiddleware(HttpContext context, RequestDelegate next)
{
    const string correlationHeader = "X-Correlation-ID";

    var incoming = context.Request.Headers[correlationHeader].ToString();
    var correlationId = IsSafeToken(incoming) ? incoming : null;

    var activity = Activity.Current;
    var traceId = activity?.TraceId.ToString() ?? context.TraceIdentifier;
    var spanId = activity?.SpanId.ToString();

    context.Items["TraceId"] = traceId;
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Trace-Id"] = traceId;
    if (correlationId is not null)
        context.Response.Headers[correlationHeader] = correlationId;

    using (LogContext.PushProperty("TraceId", traceId))
    using (LogContext.PushProperty("SpanId", spanId))
    using (correlationId is null ? null : LogContext.PushProperty("CorrelationId", correlationId))
    {
        await next(context);
    }
}

static bool IsSafeToken(string? value)
{
    if (string.IsNullOrEmpty(value) || value.Length > 64)
        return false;

    foreach (var character in value)
    {
        var allowed = character is (>= 'a' and <= 'z')
            or (>= 'A' and <= 'Z')
            or (>= '0' and <= '9')
            or '-' or '_' or '.';
        if (!allowed)
            return false;
    }

    return true;
}

internal sealed record InvoiceTrace(string InvoiceId, string? TraceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceTrace))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

A call without the header returns `X-Trace-Id` and the log line uses that same value. A call with `X-Correlation-ID: req_acme.42` echoes the header and adds `CorrelationId` to the invoice line. A header value with a newline is rejected by the server with 400 and is not logged.

```text
[23:13:15 INF] trace=932e0ad5d1a3ea4426568390ef1bd207 Loaded invoice inv_7
[23:13:15 INF] trace=0ef3201ffd9583ba0745e151b1471a47 Loaded invoice inv_8 {"CorrelationId": "req_acme.42"}
```

## Propagating it outbound

`SocketsHttpHandler` writes `traceparent` from `Activity.Current` on a real request, and SerilogTracing records that `HttpClient` call as a child span under the request. A `DelegatingHandler` copies `X-Trace-Id` and, when the inbound request had a safe correlation id, `X-Correlation-ID`. Read the correlation id from `HttpContext.Items` or from `HttpRequestMessage.Options`. `LogContext` is write-only from the handler's point of view. `IHttpContextAccessor` is null once the work has left the request, which is why a background job carries the ids on the message instead of asking the accessor. A fake `HttpMessageHandler` used in a test does not open a socket and does not write `traceparent`; the [tracing page](/building-a-saas/logging/tracing) explains that boundary and the real loopback call in the combined sample.

The sample's inner handler records headers and does not open a socket, so the delegating handler writes `traceparent` itself when the socket handler has not. The value is the same one the runtime would have written: `00-{traceId}-{spanId}-{flags}`.

Save the sample as `logging-http-client.cs` and run `dotnet run logging-http-client.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using Serilog;
using Serilog.Context;

// Propagate the request's trace and correlation id onto an outbound call.
// Save as logging-http-client.cs and run: dotnet run logging-http-client.cs

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console());

    builder.Services.AddHttpContextAccessor();
    builder.Services.AddTransient<OutboundCorrelationHandler>();
    builder.Services.AddHttpClient("billing", client => client.BaseAddress = new Uri("http://billing.internal"))
        .AddHttpMessageHandler<OutboundCorrelationHandler>()
        .ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler());

    var app = builder.Build();
    app.Use(CorrelationMiddleware);

    app.MapGet("/receipts/{invoiceId}", async (string invoiceId, IHttpClientFactory httpClientFactory, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Receipts");
        var client = httpClientFactory.CreateClient("billing");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/receipts/{invoiceId}");
        if (app.Services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Items["CorrelationId"] is string correlationId)
            request.Options.Set(OutboundCorrelationHandler.CorrelationIdOption, correlationId);

        using var response = await client.SendAsync(request);
        var sent = RecordingHandler.LastHeaders ?? new Dictionary<string, string>();
        logger.LogInformation("Asked the receipt service for invoice {InvoiceId}", invoiceId);

        return Results.Ok(new OutboundCall(
            invoiceId,
            (int)response.StatusCode,
            sent.GetValueOrDefault("traceparent"),
            sent.GetValueOrDefault("X-Trace-Id"),
            sent.GetValueOrDefault("X-Correlation-ID")));
    });

    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Billing API terminated during startup");
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

static async Task CorrelationMiddleware(HttpContext context, RequestDelegate next)
{
    var incoming = context.Request.Headers["X-Correlation-ID"].ToString();
    var correlationId = IsSafeToken(incoming) ? incoming : null;
    var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Trace-Id"] = traceId;

    using (LogContext.PushProperty("TraceId", traceId))
    using (correlationId is null ? null : LogContext.PushProperty("CorrelationId", correlationId))
    {
        await next(context);
    }
}

static bool IsSafeToken(string? value)
{
    if (string.IsNullOrEmpty(value) || value.Length > 64)
        return false;

    foreach (var character in value)
    {
        if (character is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.'))
            return false;
    }

    return true;
}

internal sealed record OutboundCall(string InvoiceId, int Status, string? Traceparent, string? TraceId, string? CorrelationId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OutboundCall))]
internal partial class BillingJsonContext : JsonSerializerContext;

sealed class OutboundCorrelationHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<string> CorrelationIdOption = new("CorrelationId");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Activity.Current is { } activity)
        {
            request.Headers.TryAddWithoutValidation("X-Trace-Id", activity.TraceId.ToString());
            // SocketsHttpHandler writes this header on a real call. The recording handler
            // below never opens a socket, so the same value is set here when it is missing.
            if (!request.Headers.Contains("traceparent"))
            {
                var flags = activity.Recorded ? "01" : "00";
                request.Headers.TryAddWithoutValidation(
                    "traceparent",
                    $"00-{activity.TraceId}-{activity.SpanId}-{flags}");
            }
        }

        if (request.Options.TryGetValue(CorrelationIdOption, out var correlationId))
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);

        return base.SendAsync(request, cancellationToken);
    }
}

sealed class RecordingHandler : HttpMessageHandler
{
    public static Dictionary<string, string>? LastHeaders { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastHeaders = request.Headers.ToDictionary(header => header.Key, header => string.Join(',', header.Value), StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
```

```text
{"invoiceId":"inv_3","status":204,"traceparent":"00-0dd1840bed9a5d90eac706fcc19eddb6-0c12a9afa421a6ec-00","traceId":"0dd1840bed9a5d90eac706fcc19eddb6","correlationId":"req_out.1"}
```

## Related Topics

- See [Request logging](/building-a-saas/logging/request-logging)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Tenants and users](/building-a-saas/logging/tenants)
- See [Background work and cost](/building-a-saas/logging/background-work)
- See [HTTP clients](/csharp/platform/http-clients)
- See [Observability](/csharp/aspnet-core/observability/overview)
