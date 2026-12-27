---
title: Overview
order: 140
---

# Chapter 12: Logging

Every billing request should leave one trail a support person can search: what happened, for which tenant, and which trace it belongs to.

## What a useful line contains

The billing API is one process serving many tenants. A line that only says "payment failed" cannot be tied to a customer, a request, or the worker that sent the receipt. A useful line names the invoice, the tenant, the user, and the trace id, and it uses the same names on the HTTP request, the outbound call, and the background job.

That is the bar for the rest of this section. The packages below are the smallest set that gets there. Later pages add the bootstrap logger, request logging, correlation, tracing, tenancy, redaction, and the sinks a deployed environment actually writes to.

## Packages

| Package | Version in these samples | Role |
| --- | --- | --- |
| Serilog.AspNetCore | 11.0.1 | Connects ASP.NET Core to Serilog. Matches the .NET 10 hosting libraries. |
| Serilog.Enrichers.Environment | 3.0.1 | Machine name and environment name |
| Serilog.Enrichers.Process | 3.0.0 | Process id |
| Serilog.Expressions | 5.1.1 | Filters such as "drop health-check paths" |
| Serilog.Formatting.Compact | 3.1.0 | One JSON object per line |
| Serilog.Sinks.Console | 6.1.2 | Console output |
| Serilog.Sinks.File | 8.0.0 | Rolling files |
| Serilog.Sinks.Async | 2.2.0 | Buffer so a slow sink does not stall the request |
| Serilog.Sinks.Seq | 9.2.0 | Local structured log server |
| Serilog.Sinks.OpenTelemetry | 4.3.1 | OTLP logs and traces |
| SerilogTracing | 2.5.1 | `Activity` spans written through Serilog |
| SerilogTracing.Expressions | 2.5.1 | Span timing functions and console tree formatter |
| SerilogTracing.Instrumentation.AspNetCore | 2.5.1 | ASP.NET Core request spans and incoming `traceparent` |
| SerilogTracing.Instrumentation.SqlClient | 2.5.1 | `Microsoft.Data.SqlClient` command spans |
| Microsoft.EntityFrameworkCore.Sqlite | 11.0.1 | SQLite provider for the runnable EF Core tracing sample |
| Microsoft.Extensions.Compliance.Redaction | 11.1.0 | Redactors for classified values |
| Microsoft.Extensions.Telemetry | 11.1.0 | LoggerMessage generator that can redact |
| Microsoft.Extensions.Hosting | 10.0.16 | Generic host for the worker samples |
| System.Text.Json | 11.0.1 | Pins past the 11.0.0 advisory pulled in by the hosting libraries |

Serilog.AspNetCore 11.0.1 brings Serilog 4.4.2 with it. The samples pin System.Text.Json 11.0.1 because 11.0.0, which the hosting packages currently pull, has published advisories. SerilogTracing 2.5.1 depends on Serilog 4.4.0 and works with the same pipeline.

## Minimal setup

`AddSerilog()` sends the framework's `ILogger` calls through the Serilog pipeline created above it. `Log.CloseAndFlushAsync()` in `finally` runs when the host stops and when startup throws, so the last events are not left in a buffer.

File-based web apps serialize responses with a source-generated `JsonSerializerContext`. The context at the bottom of the sample is that serializer. It is not part of the logging pipeline. The same shape belongs in a normal project as the app's JSON options.

Save the sample as `logging-setup.cs` and run `dotnet run logging-setup.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json.Serialization;
using Serilog;

// Minimal Serilog hookup for the billing API.
// Save as logging-setup.cs and run: dotnet run logging-setup.cs

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateLogger();

try
{
    Log.Information("Starting the billing API");

    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog();

    var app = builder.Build();
    app.MapGet("/", () => Results.Ok(new ServiceStatus("billing", "ready")));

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

internal sealed record ServiceStatus(string Service, string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ServiceStatus))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

A request to `/` prints a line like this, then the framework's own listening messages:

```text
[23:13:10 INF] Starting the billing API
[23:13:11 INF] Now listening on: http://127.0.0.1:5101
```

The framework lines are noisy. The [ASP.NET Core integration](/building-a-saas/logging/aspnet-core) page turns them down and adds the properties every line should carry.

This sample writes events. It does not write a span for the HTTP request. [SerilogTracing](/building-a-saas/logging/tracing) adds one `ActivityListenerConfiguration` listener after the logger is created and writes ASP.NET Core request spans, `HttpClient` calls, EF Core and SQL commands, and custom spans through the same Serilog pipeline. Keep the logger setup above; tracing is the next layer, not a second logging pipeline.

## Where configuration lives

These samples configure the pipeline in code so one file runs with `dotnet run`. The billing API in the repository reads the same pipeline from `appsettings.json` through `ReadFrom.Configuration`, so an operator can change a level without a new build. Both styles are on the [ASP.NET Core integration](/building-a-saas/logging/aspnet-core) page. `UseSerilog` on the host builder takes the same callback as `AddSerilog`. The samples call `AddSerilog` once. Calling both registers two pipelines.

## Pages in this section

| # | Page | What it settles |
| --- | --- | --- |
| 1 | [Bootstrap](/building-a-saas/logging/bootstrap) | A logger that exists before the host is built, and a flush when startup fails |
| 2 | [ASP.NET Core integration](/building-a-saas/logging/aspnet-core) | Levels, enrichers, and configuration |
| 3 | [Request logging](/building-a-saas/logging/request-logging) | One completion line per request |
| 4 | [Correlation](/building-a-saas/logging/correlation) | TraceId first, and an optional correlation header |
| 5 | [SerilogTracing](/building-a-saas/logging/tracing) | Spans from ASP.NET Core, HttpClient, EF Core, SQL Server, and custom sources |
| 6 | [Tenants and users](/building-a-saas/logging/tenants) | Tenant id and user id on every line of that request |
| 7 | [Structured logging](/building-a-saas/logging/structured-logging) | Templates, destructuring, and LoggerMessage |
| 8 | [Redaction](/building-a-saas/logging/redaction) | Secrets, classified values, and a test that fails if a secret is stored |
| 9 | [Sinks](/building-a-saas/logging/sinks) | Console, formatters, files, Seq, OpenTelemetry, and SelfLog |
| 10 | [Exceptions](/building-a-saas/logging/exceptions) | One error log and a problem document that carries the trace id |
| 11 | [Background work and cost](/building-a-saas/logging/background-work) | Workers, sampling, and hot paths |
| 12 | [Testing](/building-a-saas/logging/testing) | Proving the level overrides and the sampling filter |
| 13 | [Combined sample](/building-a-saas/logging/everything) | The same pipeline in one file |
| 14 | [Production checklist](/building-a-saas/logging/production-checklist) | The list to walk before a deploy |

## Related Topics

- See [Monitoring and operations](/building-a-saas/12-monitoring-operations/overview)
- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Platform logging](/csharp/platform/logging)
- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)

---

**Next:** [Chapter 13: Monitoring & Operations](/building-a-saas/12-monitoring-operations/overview)
