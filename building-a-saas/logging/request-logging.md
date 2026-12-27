---
title: Request logging
order: 110
---

# Request logging

One completion line per HTTP request is enough. The framework's start and finish lines are not.

## Placement

`UseSerilogRequestLogging` times everything that runs inside it and writes the line when the rest of the pipeline returns. Register it early, before endpoints, so the elapsed time covers authentication, the tenant check, and the action. Register the exception handler inside it so a thrown exception has already been turned into a status code by the time the line is written. Middleware registered before it, such as static files, is not included in the timing. That is how a noisy handler stays out of the request log.

The completion line is written after the inner pipeline returns. A `LogContext` property pushed by middleware inside the request logger is still active at that moment. A property pushed by middleware outside it has already been disposed. Values you only know at the end of the request, such as the endpoint name and the status code, are attached with `EnrichDiagnosticContext`, which runs while the `HttpContext` is still available.

## With SerilogTracing

If the application uses [SerilogTracing](/building-a-saas/logging/tracing), the request completion line is the ASP.NET Core request span. Add `Instrument.AspNetCoreRequests()` to the listener and do not also call `UseSerilogRequestLogging`; both write one completion event per request, so registering both produces two lines.

The equivalent settings live on `HttpRequestInActivityInstrumentationOptions`:

- Set `MessageTemplate` to `"HTTP {RequestMethod} {RequestPath} responded {StatusCode}"` to keep the same line as the `UseSerilogRequestLogging` sample. The duration is printed by the formatter with `Milliseconds(Elapsed())` rather than through the template.
- Use `PostSamplingFilter = context => !context.Request.Path.StartsWithSegments("/health")` to drop health probes. The request span never starts, so it writes no line. The same filter is where the favicon and static files stay out.
- Use `GetRequestProperties` or `GetResponseProperties` when the property needs the request or response at that moment. Set tags on `Activity.Current` from middleware for values such as `TenantId` and `UserId`; tags stay on the span after the middleware's `LogContext` scope ends. `GetRequestProperties` runs before authentication and forwarded headers. Put `UserId` and the client IP in `GetResponseProperties`, and copy `RequestMethod` and `RequestPath` yourself because a custom callback replaces those defaults. Until forwarded headers have accepted `X-Forwarded-For`, the socket address is the client IP.
- Set `InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)` on the listener when the logger override for `Microsoft` is Warning. Without it the listener returns `None` before sampling, and ASP.NET logs an activity whose message is only the HTTP method. See [The line that says only POST](/building-a-saas/logging/tracing#the-line-that-says-only-post).
- A response of 500 or higher is an Error span. A 4xx response or a slow 200 is not automatically Warning. If that grading is a requirement, keep `UseSerilogRequestLogging` for the completion line or emit an explicit Warning when the policy says so.

```csharp
using var listener = new ActivityListenerConfiguration()
    .InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Instrument.AspNetCoreRequests(options =>
    {
        options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode}";
        options.PostSamplingFilter = context => !context.Request.Path.StartsWithSegments("/health");
    })
    .TraceToSharedLogger();
```

The [tracing page](/building-a-saas/logging/tracing) has the complete request-span sample and the health, tenant, and `traceparent` checks.

## The message, the level, and what stays off the line

The template names the method, the path, the status code, and the elapsed milliseconds. `IncludeQueryInRequestPath` stays false. Reset tokens and API keys show up in query strings, and the path is enough to find the route.

`GetLevel` picks the level from the outcome:

- A health path is Verbose. The minimum level is Information, so the line is dropped. The probe still runs.
- An exception or a status of 500 or above is Error.
- A status of 400 or above, or a request that took at least a second, is Warning.
- Everything else is Information.

`EnrichDiagnosticContext` adds the tenant, the user, the endpoint display name, and the socket address. Log the socket address until `ForwardedHeaders` is configured. The `X-Forwarded-For` header is client-controlled, so it is not a client IP until the forwarded-headers middleware has accepted it.

Serilog.Expressions can drop the same health traffic with `Filter.ByExcluding("RequestPath like '/health%'")`. The level callback and the filter agree: a health probe does not get a completion line. The filter also drops any other event that carries a `RequestPath` under `/health`.

ASP.NET Core also has `HttpLogging` and `W3CLogger`. `HttpLogging` can write headers and bodies. `W3CLogger` writes an IIS-style access file. Neither is the W3C traceparent header used for correlation. The billing API leaves both off. The completion line already records the outcome, and a body log is where passwords and card numbers end up. If a diagnostic session turns `HttpLogging` on, pair it with `AddHttpLoggingRedaction`, allow only the headers you mean to keep, and classify `Authorization` and `Cookie` so their values are redacted. That configuration is covered with the rest of redaction.

Save the sample as `logging-request.cs` and run `dotnet run logging-request.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1
#:package Serilog.Expressions@5.1.1

using System.Text.Json.Serialization;
using Serilog;
using Serilog.Events;

// One completion line per HTTP request, with health checks left quiet.
// Save as logging-request.cs and run: dotnet run logging-request.cs

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .Enrich.FromLogContext()
        .Filter.ByExcluding("RequestPath like '/health%'")
        .WriteTo.Console());

    var app = builder.Build();

    app.Use(async (context, next) =>
    {
        context.Items["TenantId"] = context.Request.Headers.TryGetValue("X-Tenant-Id", out var tenant)
            && !string.IsNullOrWhiteSpace(tenant)
            ? tenant.ToString()
            : "anonymous";
        context.Items["UserId"] = "user_demo";
        await next();
    });

    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
        options.IncludeQueryInRequestPath = false;
        options.GetLevel = (httpContext, elapsed, exception) =>
        {
            if (httpContext.Request.Path.StartsWithSegments("/health"))
                return LogEventLevel.Verbose;

            if (exception is not null || httpContext.Response.StatusCode >= 500)
                return LogEventLevel.Error;

            if (httpContext.Response.StatusCode >= 400 || elapsed >= 1000)
                return LogEventLevel.Warning;

            return LogEventLevel.Information;
        };
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("TenantId", httpContext.Items["TenantId"]);
            diagnosticContext.Set("UserId", httpContext.Items["UserId"]);
            diagnosticContext.Set("EndpointName", httpContext.GetEndpoint()?.DisplayName);
            diagnosticContext.Set("ClientIp", httpContext.Connection.RemoteIpAddress?.ToString());
        };
    });

    app.MapGet("/health", () => Results.Ok(new ProbeStatus("Healthy")));
    app.MapGet("/invoices/{invoiceId}", (string invoiceId) => Results.Ok(new InvoiceBody(invoiceId)));
    app.MapGet("/slow", async () =>
    {
        await Task.Delay(1100);
        return Results.Ok(new ProbeStatus("slow"));
    });
    app.MapGet("/missing", () => Results.NotFound());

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

internal sealed record ProbeStatus(string Status);
internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeStatus))]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

`/invoices/inv_7` is Information. `/missing` is Warning because of the 404. `/slow` is Warning because it took more than a second. `/health` returns 200 and does not produce a completion line.

```text
[23:13:13 INF] HTTP GET /invoices/inv_7 responded 200 in 19.0537 ms
[23:13:13 WRN] HTTP GET /missing responded 404 in 0.2478 ms
[23:13:14 WRN] HTTP GET /slow responded 200 in 1102.3538 ms
```

## Related Topics

- See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Correlation](/building-a-saas/logging/correlation)
- See [Tenants and users](/building-a-saas/logging/tenants)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Health checks](/csharp/aspnet-core/observability/health-checks)
