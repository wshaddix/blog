---
title: Combined sample
order: 125
---

# Combined sample

The billing API's logging pipeline in one file, from the bootstrap logger through the worker that continues the request's trace.

## What one request shows

`POST /invoices/{invoiceId}/pay` with a tenant, a user, and a correlation id writes the payment, then the worker, on the same trace id. The response body repeats both trace ids so you can see they match. `GET /receipts/{invoiceId}` records the outbound `traceparent`. `POST /accounts/reset` stores the signup with the password masked. `GET /invoices/boom` returns a problem document and a single error log. `GET /health` returns 200 and does not produce a completion line.

Save the sample as `logging-everything.cs` and run `dotnet run logging-everything.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package Serilog.Enrichers.Environment@3.0.1
#:package Serilog.Enrichers.Process@3.0.0
#:package Serilog.Expressions@5.1.1
#:package Microsoft.Extensions.Compliance.Redaction@11.1.0
#:package Microsoft.Extensions.Telemetry@11.1.0
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Serilog;
using Serilog.Context;
using Serilog.Events;

// The billing API's logging pipeline in one file: bootstrap, levels, enrichers,
// request logging, correlation, tenant, outbound calls, a worker, redaction, and problem details.
// Save as logging-everything.cs and run: dotnet run logging-everything.cs

AppContext.SetSwitch("Serilog.Capturing.IsStructureValueSupported", true);

var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0";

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
    builder.Logging.ClearProviders();
    builder.Services.AddRedaction(redaction =>
        redaction.SetRedactor<MaskRedactor>(DataTaxonomy.Secret));
    builder.Logging.EnableRedaction();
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
        .Filter.ByExcluding("RequestPath like '/health%'")
        .Destructure.ByTransforming<Signup>(signup => new { signup.Email, Password = "****" })
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}{Exception}"));

    builder.Services.AddProblemDetails();
    builder.Services.AddExceptionHandler<BillingExceptionHandler>();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<InvoiceQueue>();
    builder.Services.AddHostedService<InvoiceWorker>();
    builder.Services.AddTransient<OutboundCorrelationHandler>();
    builder.Services.AddHttpClient("receipts", client => client.BaseAddress = new Uri("http://receipts.internal"))
        .AddHttpMessageHandler<OutboundCorrelationHandler>()
        .ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler());

    var app = builder.Build();
    app.Use(CorrelationMiddleware);
    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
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
    app.UseExceptionHandler();
    app.Use(TenantMiddleware);

    app.MapGet("/health", () => Results.Ok(new HealthStatus("Healthy")));

    app.MapPost("/invoices/{invoiceId}/pay", async (
        string invoiceId,
        HttpContext httpContext,
        InvoiceQueue queue,
        ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Marked invoice {InvoiceId} paid", invoiceId);

        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        var spanId = Activity.Current?.SpanId.ToString() ?? ActivitySpanId.CreateRandom().ToString();
        var correlationId = httpContext.Items["CorrelationId"] as string ?? traceId;
        var tenantId = (string)httpContext.Items["TenantId"]!;
        var userId = (string)httpContext.Items["UserId"]!;

        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.Writer.WriteAsync(new InvoiceJob(invoiceId, tenantId, userId, traceId, spanId, correlationId, completed));
        var workerTrace = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        return Results.Ok(new PaymentResult(invoiceId, tenantId, userId, traceId, workerTrace));
    });

    app.MapPost("/accounts/reset", (Signup signup, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Accounts");
        logger.LogInformation("Signup {@Signup}", signup);
        BillingLog.ResetRequested(logger, signup.Password);
        return Results.Accepted();
    });

    app.MapGet("/receipts/{invoiceId}", async (string invoiceId, IHttpClientFactory httpClientFactory, IHttpContextAccessor accessor) =>
    {
        var client = httpClientFactory.CreateClient("receipts");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/receipts/{invoiceId}");
        if (accessor.HttpContext?.Items["CorrelationId"] is string correlationId)
            request.Options.Set(OutboundCorrelationHandler.CorrelationIdOption, correlationId);

        using var response = await client.SendAsync(request);
        var sent = RecordingHandler.LastHeaders ?? new Dictionary<string, string>();
        return Results.Ok(new OutboundCall(
            invoiceId,
            sent.GetValueOrDefault("traceparent"),
            sent.GetValueOrDefault("X-Trace-Id"),
            sent.GetValueOrDefault("X-Correlation-ID")));
    });

    app.MapGet("/invoices/{invoiceId}", (string invoiceId) =>
        invoiceId == "boom"
            ? throw new InvalidOperationException("The payment provider timed out.")
            : Results.Ok(new InvoiceBody(invoiceId)));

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
    const string headerName = "X-Correlation-ID";
    var incoming = context.Request.Headers[headerName].ToString();
    var correlationId = IsSafeToken(incoming) ? incoming : null;
    var activity = Activity.Current;
    var traceId = activity?.TraceId.ToString() ?? context.TraceIdentifier;

    context.Items["TraceId"] = traceId;
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Trace-Id"] = traceId;
    if (correlationId is not null)
        context.Response.Headers[headerName] = correlationId;

    using (LogContext.PushProperty("TraceId", traceId))
    using (LogContext.PushProperty("SpanId", activity?.SpanId.ToString()))
    using (correlationId is null ? null : LogContext.PushProperty("CorrelationId", correlationId))
    {
        await next(context);
    }
}

static async Task TenantMiddleware(HttpContext context, RequestDelegate next)
{
    if (context.Request.Path.StartsWithSegments("/health"))
    {
        await next(context);
        return;
    }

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

internal sealed record Signup(string Email, string Password);
internal sealed record HealthStatus(string Status);
internal sealed record InvoiceBody(string InvoiceId);
internal sealed record PaymentResult(string InvoiceId, string TenantId, string UserId, string TraceId, string WorkerTrace);
internal sealed record OutboundCall(string InvoiceId, string? Traceparent, string? TraceId, string? CorrelationId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Signup))]
[JsonSerializable(typeof(HealthStatus))]
[JsonSerializable(typeof(InvoiceBody))]
[JsonSerializable(typeof(PaymentResult))]
[JsonSerializable(typeof(OutboundCall))]
internal partial class BillingJsonContext : JsonSerializerContext;

static class DataTaxonomy
{
    public static DataClassification Secret => new("Billing", nameof(Secret));
}

sealed class SecretDataAttribute : DataClassificationAttribute
{
    public SecretDataAttribute() : base(DataTaxonomy.Secret) { }
}

static partial class BillingLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset requested for {Email}")]
    public static partial void ResetRequested(Microsoft.Extensions.Logging.ILogger logger, [SecretData] string email);
}

sealed class MaskRedactor : Redactor
{
    private const string Mask = "****";
    public override int GetRedactedLength(ReadOnlySpan<char> input) => Mask.Length;
    public override int Redact(ReadOnlySpan<char> source, Span<char> destination)
    {
        Mask.AsSpan().CopyTo(destination);
        return Mask.Length;
    }
}

sealed class BillingExceptionHandler(ILogger<BillingExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        logger.LogError(exception, "Unhandled failure for {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
        await Results.Problem(
            title: "The request could not be completed.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
        ).ExecuteAsync(httpContext);
        return true;
    }
}

sealed record InvoiceJob(
    string InvoiceId,
    string TenantId,
    string UserId,
    string TraceId,
    string ParentSpanId,
    string CorrelationId,
    TaskCompletionSource<string> Completed);

sealed class InvoiceQueue
{
    private readonly Channel<InvoiceJob> _channel = Channel.CreateBounded<InvoiceJob>(20);
    public ChannelWriter<InvoiceJob> Writer => _channel.Writer;
    public ChannelReader<InvoiceJob> Reader => _channel.Reader;
}

sealed class InvoiceWorker(InvoiceQueue queue, ILogger<InvoiceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
        {
            var parentTrace = ActivityTraceId.CreateFromString(job.TraceId);
            var parentSpan = ActivitySpanId.CreateFromString(job.ParentSpanId);
            using var activity = new Activity("InvoiceJob");
            activity.SetParentId(parentTrace, parentSpan, ActivityTraceFlags.Recorded);
            activity.Start();

            using (logger.BeginScope(new Dictionary<string, object>
            {
                ["TenantId"] = job.TenantId,
                ["UserId"] = job.UserId,
                ["CorrelationId"] = job.CorrelationId
            }))
            {
                logger.LogInformation("Sending invoice {InvoiceId}", job.InvoiceId);
            }

            job.Completed.TrySetResult(activity.TraceId.ToString());
        }
    }
}

sealed class OutboundCorrelationHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<string> CorrelationIdOption = new("CorrelationId");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Activity.Current is { } activity)
        {
            request.Headers.TryAddWithoutValidation("X-Trace-Id", activity.TraceId.ToString());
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
        LastHeaders = request.Headers.ToDictionary(
            header => header.Key,
            header => string.Join(',', header.Value),
            StringComparer.OrdinalIgnoreCase);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
```

A payment for `inv_5` returned:

```text
{"invoiceId":"inv_5","tenantId":"ten_acme","userId":"user_ada","traceId":"f747cacec8bbe6ecddb8dbe34303f48e","workerTrace":"f747cacec8bbe6ecddb8dbe34303f48e"}
```

```text
[INF] trace=f747cacec8bbe6ecddb8dbe34303f48e Marked invoice inv_5 paid {"TenantId": "ten_acme", "UserId": "user_ada", "CorrelationId": "req_pay.1"}
[INF] trace=f747cacec8bbe6ecddb8dbe34303f48e Sending invoice inv_5 {"TenantId": "ten_acme", "UserId": "user_ada", "CorrelationId": "req_pay.1"}
```

The signup line stored `Password` as `****`. The literal password was not in the output.

## Related Topics

- See [Production checklist](/building-a-saas/logging/production-checklist)
- See [Correlation](/building-a-saas/logging/correlation)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Background work and cost](/building-a-saas/logging/background-work)
