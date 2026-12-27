---
title: Bootstrap
order: 130
---

# Bootstrap logger

Startup failures have to be logged before the host exists, and they have to be flushed before the process exits.

## Why two stages

`WebApplication.CreateBuilder` reads configuration, builds the service provider, and can throw while it does that. A logger created only after `Build()` never sees those exceptions. The billing API therefore creates a bootstrap logger on the first line, then replaces it with the full pipeline once configuration and dependency injection exist.

`CreateBootstrapLogger()` is the first stage. It writes immediately, and Serilog can reconfigure that same logger when `AddSerilog` runs. The callback is the second stage: it can read `IConfiguration`, pull enrichers from dependency injection with `ReadFrom.Services`, and choose sinks that the bootstrap logger does not know about yet. The final logger replaces the bootstrap logger. A sink you want in both stages, such as the console during local development, is listed in both places.

[SerilogTracing](/building-a-saas/logging/tracing) adds one more line after the bootstrap logger. `TraceToSharedLogger()` follows whatever `Log.Logger` is current, so the listener created during startup writes spans through the final logger after `AddSerilog` replaces the bootstrap logger. Declare it once for the life of the process and dispose it after the final flush:

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

using var listener = new ActivityListenerConfiguration()
    .TraceToSharedLogger();
```

The spans that complete before the host starts, such as startup validation work you wrap in `StartActivity`, are written through the bootstrap logger. Once the host is running they go through the final pipeline with the same enrichers and sinks as the rest of the application.

## Failure and flush

The `try` wraps host construction and `RunAsync`. The `catch` writes a fatal event with the exception. The `finally` calls `Log.CloseAndFlushAsync()` so a file or network sink empties its buffer even when the process is about to exit with a failure code. `CloseAndFlushAsync` is the call to use. A synchronous flush on the shutdown path blocks a thread you may not have, and an unflushed buffer is how the last fatal event disappears.

Set `FAIL_STARTUP=1` when you run the sample. The process exits with code 1 and the console shows the bootstrap line plus the fatal event:

```text
[23:09:15 INF] Bootstrap logger is ready
[23:09:15 FTL] Billing API terminated during startup
System.InvalidOperationException: Billing connection string is missing.
```

Without that variable the host starts, `/` returns the status document, and the "Billing API is listening" line is written by the final logger.

Save the sample as `logging-bootstrap.cs` and run `dotnet run logging-bootstrap.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json.Serialization;
using Serilog;

// Two-stage startup: a bootstrap logger exists before the host is built.
// Save as logging-bootstrap.cs and run: dotnet run logging-bootstrap.cs
// Set FAIL_STARTUP=1 to see a startup failure flushed before the process exits.

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Bootstrap logger is ready");

    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console());

    if (Environment.GetEnvironmentVariable("FAIL_STARTUP") == "1")
        throw new InvalidOperationException("Billing connection string is missing.");

    var app = builder.Build();
    app.MapGet("/", () => Results.Ok(new ServiceStatus("billing", "ready")));
    Log.Information("Billing API is listening");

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

## Related Topics

- See [Logging overview](/building-a-saas/logging/overview)
- See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Sinks](/building-a-saas/logging/sinks)
- See [Exceptions](/building-a-saas/logging/exceptions)
