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
