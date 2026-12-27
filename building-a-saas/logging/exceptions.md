---
title: Exceptions
order: 50
---

# Exceptions

An unknown failure is logged once, at the edge, and the client receives a problem document whose `traceId` is the same id as the log line.

## Log once

A service that logs an error and rethrows, and a handler that logs the same error, produces two stack traces for one failure. Known outcomes are not errors: a missing invoice returns 404 from the endpoint and is not logged as an exception. Unexpected exceptions bubble to `IExceptionHandler`.

The handler is a singleton. It logs with the request method and path, then writes the problem document and returns true. Returning true without writing a response leaves the client with an empty 404. `UseExceptionHandler()` is what invokes the handlers. Registering the class alone does nothing.

`UseSerilogRequestLogging` is outside the exception handler. The handler sets the status code, then the request logger records that status. The request line for a crash is Error. The handler's own line is the one that carries the exception.

With [SerilogTracing](/building-a-saas/logging/tracing), the request span takes the place of that completion line. A response of 500 or higher marks the span as Error, and the handler's error log is still the single event that carries the exception. The problem document keeps `Activity.Current.TraceId`, which is the trace id on both the handler log and the request span. Do not register `UseSerilogRequestLogging` as well or the request gets a second completion line.

## The problem document

`AddProblemDetails` is required so `UseExceptionHandler()` has a fallback when no handler claims the exception. The handler in this sample always claims it and writes the body itself. The `traceId` extension is `Activity.Current.TraceId`, the same 32-character value printed as `{TraceId}` on the log line. The response title is a fixed sentence. The exception message and the stack stay in the log.

In Development the framework's exception page can include the exception text. Run the sample with `ASPNETCORE_ENVIRONMENT=Production` to see the body a customer receives.

Save the sample as `logging-exceptions.cs` and run `dotnet run logging-exceptions.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Serilog;
using Serilog.Events;

// Log an unknown failure once, and return a problem document that carries the trace id.
// Save as logging-exceptions.cs and run: dotnet run logging-exceptions.cs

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
        .WriteTo.Console());

    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions["traceId"] =
                Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        };
    });
    builder.Services.AddExceptionHandler<BillingExceptionHandler>();

    var app = builder.Build();
    app.UseSerilogRequestLogging();
    app.UseExceptionHandler();

    app.MapGet("/invoices/{invoiceId}", (string invoiceId) =>
    {
        if (invoiceId == "missing")
            return Results.Problem(
                title: "Invoice was not found.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: new Dictionary<string, object?>
                {
                    ["traceId"] = Activity.Current?.TraceId.ToString()
                });

        if (invoiceId == "boom")
            throw new InvalidOperationException("The payment provider timed out.");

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

sealed class BillingExceptionHandler(ILogger<BillingExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        logger.LogError(
            exception,
            "Unhandled failure for {Method} {Path}",
            httpContext.Request.Method,
            httpContext.Request.Path);

        await Results.Problem(
            title: "The request could not be completed.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
        ).ExecuteAsync(httpContext);

        return true;
    }
}

internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

`/invoices/inv_1` is 200. `/invoices/missing` is a 404 problem document and is not an error log. `/invoices/boom` is one error log plus a 500 problem document. The `traceId` in the body matches the trace on the log line.

```text
[23:13:17 INF] HTTP GET /invoices/inv_1 responded 200 in 18.0402 ms
[23:13:17 INF] HTTP GET /invoices/missing responded 404 in 12.8974 ms
[23:13:17 ERR] Unhandled failure for GET /invoices/boom
System.InvalidOperationException: The payment provider timed out.
[23:13:17 ERR] HTTP GET /invoices/boom responded 500 in 9.6075 ms
```

```json
{"title":"The request could not be completed.","status":500,"traceId":"88e29355a820083e5db3d62883406667"}
```

## Related Topics

- See [Request logging](/building-a-saas/logging/request-logging)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Correlation](/building-a-saas/logging/correlation)
- See [Error handling](/csharp/aspnet-core/web-apis/error-handling)
- See [API development](/building-a-saas/06-api-development/overview)
