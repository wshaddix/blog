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
