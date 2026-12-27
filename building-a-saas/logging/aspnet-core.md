---
title: ASP.NET Core integration
order: 120
---

# ASP.NET Core integration

The billing API keeps Information for its own events, Warning for the framework, and a fixed set of properties on every line.

## AddSerilog and UseSerilog

`builder.Services.AddSerilog(...)` is the registration used here. It redirects `ILogger<T>` through Serilog and, when you pass the callback, builds the final logger with access to configuration and the service provider. `builder.Host.UseSerilog(...)` is the host-builder method with the same callback shape. Use one of them. The samples use `AddSerilog`.

```csharp
builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Services(services)
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console());
```

## Levels

Information is the level for something a support person would search: an invoice loaded, a receipt queued, a request completed. Debug stays off in every deployed environment. Warning is for a finished request that was slow or rejected. Error is a failed operation. Fatal is reserved for a process that cannot serve traffic.

The framework logs a line for every request start, endpoint, and status write. Those bury the billing events. Override `Microsoft` and `System` to Warning, then put `Microsoft.Hosting.Lifetime` back to Information so "now listening" and "application started" still appear. Entity Framework command text belongs at Warning in production as well. Turn it up to Information on a developer machine when you are reading a specific query, then put it back.

| Source | Minimum level | Why |
| --- | --- | --- |
| (default) | Information | Billing events and request completion |
| Microsoft | Warning | Framework request chatter |
| Microsoft.Hosting.Lifetime | Information | Process start and stop |
| System | Warning | Runtime noise |
| Microsoft.EntityFrameworkCore.Database.Command | Warning in production | SQL text is large and can contain parameter values |

The longer prefix wins. `Microsoft.Hosting.Lifetime` is more specific than `Microsoft`, so lifetime events stay at Information while the rest of `Microsoft.*` stays at Warning.

## Tracing and level overrides

When [SerilogTracing](/building-a-saas/logging/tracing) is installed, the same level overrides apply to spans. An activity's `ActivitySource` name is used as the logger source context, so `MinimumLevel.Override("Microsoft", LogEventLevel.Warning)` suppresses spans from `Microsoft.EntityFrameworkCore` as well as its ordinary log lines, and `MinimumLevel.Override("System", LogEventLevel.Warning)` suppresses `System.Net.Http` `HttpClient` spans.

Keep the broad overrides for quiet logs, then make a specific exception for the span source you need. If `System.Net.Http` is raised to Information, also drop the framework's Information log lines from that source by keeping only events with `SpanStartTimestamp`:

```csharp
builder.Services.AddSerilog((services, configuration) => configuration
    .ReadFrom.Services(services)
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .MinimumLevel.Override("System", LogEventLevel.Warning)
    .MinimumLevel.Override("System.Net.Http", LogEventLevel.Information)
    .Filter.ByExcluding(logEvent =>
        logEvent.Properties.TryGetValue("SourceContext", out var source) &&
        source.ToString().Contains("System.Net.Http", StringComparison.Ordinal) &&
        !logEvent.Properties.ContainsKey("SpanStartTimestamp"))
    .WriteTo.Console());
```

A SerilogTracing `InitialLevel.Override("Source.Name", LogEventLevel.Debug)` on the listener's `ActivityListenerConfiguration` is the other control: it sets the level assigned to activities from that source when they start. The logger still performs its normal level check, so assigning `Debug` suppresses the source when the logger minimum is Information, and an override alone does not turn Debug output on. Use it for third-party sources such as `Npgsql`; use the logger minimum-level override when you also want ordinary log events from the same prefix.

When the logger override for `Microsoft` is Warning, also set `InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)` on the listener. The listener calls `IsEnabled` with that initial level before it samples. The default initial level is Information, `IsEnabled(Information)` is false, and the listener returns `ActivitySamplingResult.None`. ASP.NET then creates an activity whose display name is only the HTTP method, and that activity can be logged as `POST` with no path. The request span is a separate event. An initial level of Information or Debug fails the same check. The [tracing page](/building-a-saas/logging/tracing#the-line-that-says-only-post) shows the override, the sampling result to use for sources you are not recording, and the filter that drops a method-only span if one is still recorded.

## Enrichers

`FromLogContext` is what makes a property pushed during a request appear on later lines. Without it, `LogContext.PushProperty` and `ILogger.BeginScope` do nothing visible. The other enrichers are stable facts about the process:

- `WithMachineName` and `WithProcessId` tell you which instance wrote the line when several copies run.
- `WithEnvironmentName` reads `ASPNETCORE_ENVIRONMENT`, then `DOTNET_ENVIRONMENT`, and falls back to Production.
- `Application` and `Version` are ordinary properties. The version comes from the entry assembly so a log search can be limited to one build.

## Configuration in code and in JSON

The sample below configures the pipeline in code. In the real project the same shape lives under a `Serilog` section and is loaded with `ReadFrom.Configuration`. Operators can then change a level without shipping a build. Single-file publishes do not discover sink assemblies automatically, so the `Using` array names them.

```json
{
  "Serilog": {
    "Using": [ "Serilog.Sinks.Console", "Serilog.Enrichers.Environment", "Serilog.Enrichers.Process" ],
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "Microsoft": "Warning",
        "Microsoft.Hosting.Lifetime": "Information",
        "System": "Warning"
      }
    },
    "Enrich": [ "FromLogContext", "WithMachineName", "WithEnvironmentName", "WithProcessId" ],
    "Properties": {
      "Application": "Billing"
    },
    "WriteTo": [
      { "Name": "Console" }
    ]
  }
}
```

Reload-on-change updates the default level and the overrides that already exist. Adding a new override key at runtime is not picked up. Keep the keys you might tune in the file from the start.

Save the sample as `logging-aspnet.cs` and run `dotnet run logging-aspnet.cs`. A call to `/invoices/inv_7` logs the invoice on one line that already carries the machine, the environment, the process, the application name, and the version:

```text
[23:13:12 INF] Billing.Invoices Loaded invoice inv_7 {"MachineName": "cursor", "EnvironmentName": "Development", "ProcessId": 6014, "Application": "Billing", "Version": "1.0.0.0"}
```

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1
#:package Serilog.Enrichers.Environment@3.0.1
#:package Serilog.Enrichers.Process@3.0.0

using System.Reflection;
using System.Text.Json.Serialization;
using Serilog;
using Serilog.Events;

// Levels, enrichers, and code configuration for the billing API.
// Save as logging-aspnet.cs and run: dotnet run logging-aspnet.cs
// The same pipeline can be loaded from appsettings.json with ReadFrom.Configuration.
// That JSON is shown on the ASP.NET Core page. This file stays runnable on its own.

var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0";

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
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithEnvironmentName()
        .Enrich.WithProcessId()
        .Enrich.WithProperty("Application", "Billing")
        .Enrich.WithProperty("Version", version)
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}"));

    var app = builder.Build();
    app.MapGet("/invoices/{invoiceId}", (string invoiceId, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Loaded invoice {InvoiceId}", invoiceId);
        return Results.Ok(new InvoiceBody(invoiceId));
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

internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

## Related Topics

- See [Bootstrap](/building-a-saas/logging/bootstrap)
- See [Request logging](/building-a-saas/logging/request-logging)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [Configuration and options](/csharp/platform/configuration-and-options)
