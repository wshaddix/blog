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
