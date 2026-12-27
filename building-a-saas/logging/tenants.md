---
title: Tenants and users
order: 90
---

# Tenants and users

A line that names an invoice and not the tenant can be matched to the wrong customer. Every line written while a tenant's request runs carries that tenant and that user.

## Where the ids come from

In the billing API the tenant id and the user id are claims set by authentication. The sample reads `X-Tenant-Id` and `X-User-Id` so it can run without the identity stack. The middleware is the same either way: resolve the two ids, reject anything that is not a short token, store them on `HttpContext.Items`, and push them with `LogContext.PushProperty` for the rest of the request.

The token rule matches the correlation header. A newline or a paragraph of text is not a tenant id, and it must not become one in the log. A request that fails the check returns 400 and does not call the endpoint.

`EnrichDiagnosticContext` on the request logger copies the same items onto the completion line. That callback still has the `HttpContext` after the tenant middleware returns, which is what puts `TenantId` on the completion event even if you later move the middleware.

With [SerilogTracing](/building-a-saas/logging/tracing), the request completion event is the ASP.NET Core request span. The `LogContext` scope in the middleware is gone by the time the span stops, so also set `Activity.Current?.SetTag("TenantId", tenantId)` and `Activity.Current?.SetTag("UserId", userId)` while the request is running. Application log lines still use the `LogContext` properties; the span keeps the tags. A user id that authentication assigns later is missing when the span starts. Copy `UserId`, and the client IP after forwarded headers have run, in `GetResponseProperties`. `GetRequestProperties` runs too early for either value.

## What stays off the line

Log the invoice id and the fact that it was marked paid. Do not log another tenant's row, the invoice notes, or a payload that was loaded for a different tenant and then filtered out. A cross-tenant read that returns 404 is a Warning with both ids and the id that was asked for. It is not an Information line that includes the other tenant's data "for debugging."

The same two properties go on cache keys, outbound calls, and jobs. The [background worker](/building-a-saas/logging/background-work) reads them from the message, because there is no HTTP request to push them from.

Save the sample as `logging-tenant.cs` and run `dotnet run logging-tenant.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json.Serialization;
using Serilog;
using Serilog.Context;
using Serilog.Events;

// Stamp the tenant and the user onto every line written while their request runs.
// Save as logging-tenant.cs and run: dotnet run logging-tenant.cs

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
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}"));

    var app = builder.Build();
    app.Use(TenantMiddleware);
    app.UseSerilogRequestLogging(options =>
    {
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("TenantId", httpContext.Items["TenantId"]);
            diagnosticContext.Set("UserId", httpContext.Items["UserId"]);
        };
    });

    app.MapPost("/invoices/{invoiceId}/pay", (string invoiceId, ILoggerFactory loggerFactory, HttpContext httpContext) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Marked invoice {InvoiceId} paid", invoiceId);
        return Results.Ok(new PaymentResult(
            invoiceId,
            httpContext.Items["TenantId"] as string,
            httpContext.Items["UserId"] as string));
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

static async Task TenantMiddleware(HttpContext context, RequestDelegate next)
{
    var tenantId = context.Request.Headers["X-Tenant-Id"].ToString();
    var userId = context.Request.Headers["X-User-Id"].ToString();

    if (!IsSafeToken(tenantId) || !IsSafeToken(userId))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("Tenant id and user id must be short tokens.");
        return;
    }

    context.Items["TenantId"] = tenantId;
    context.Items["UserId"] = userId;

    using (LogContext.PushProperty("TenantId", tenantId))
    using (LogContext.PushProperty("UserId", userId))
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

internal sealed record PaymentResult(string InvoiceId, string? TenantId, string? UserId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PaymentResult))]
internal partial class BillingJsonContext : JsonSerializerContext;
```

```text
[23:13:16 INF] Marked invoice inv_4 paid {"UserId": "user_ada", "TenantId": "ten_acme"}
[23:13:16 INF] HTTP POST /invoices/inv_4/pay responded 200 in 20.9019 ms {"TenantId": "ten_acme", "UserId": "user_ada"}
```

A tenant header that contains a newline is 400, and the invoice line is not written.

## Related Topics

- See [Correlation](/building-a-saas/logging/correlation)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Multi-tenancy](/building-a-saas/05-multi-tenancy/overview)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Request logging](/building-a-saas/logging/request-logging)
