---
title: Background work and cost
order: 40
---

# Background work and cost

A job has no HTTP request. The trace, the tenant, and the user have to be copied onto the message or they disappear at the boundary.

## Flowing the ids

When the request enqueues work, copy `Activity.Current.TraceId`, `Activity.Current.SpanId`, the correlation id, the tenant id, and the user id onto the job. The worker rebuilds an `ActivityContext` with `isRemote: true`, starts a consumer span with `Log.Logger.StartActivity(ActivityKind.Consumer, parentContext, ...)`, and adds the tenant, user, and correlation id as span properties. The same ids go on `BeginScope` (or `LogContext.PushProperty`) for the worker's own log lines. `StartActivity` writes the worker span through the Serilog pipeline, and the worker's lines carry the same trace id as the request that queued them.

`IHttpContextAccessor` is null on the worker thread. Do not look the tenant up from it. The message is the source.

The sample is a hosted service. It reads one job, continues the parent trace with a `StartActivity` consumer span, logs the invoice, and checks that the new span's trace id equals the parent's. Save it as `logging-workers.cs` and run `dotnet run logging-workers.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Worker
#:package Microsoft.Extensions.Hosting@10.0.16
#:package Serilog.Extensions.Hosting@11.0.1
#:package Serilog.Sinks.Console@6.1.2
#:package SerilogTracing@2.5.1

using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;
using SerilogTracing;

// A hosted worker continues the trace and tenant that were current when the job was queued.
// Save as logging-workers.cs and run: dotnet run logging-workers.cs

var parentTrace = ActivityTraceId.CreateRandom();
var parentSpan = ActivitySpanId.CreateRandom();

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}")
    .CreateBootstrapLogger();

using var listener = new ActivityListenerConfiguration().TraceToSharedLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: "[{Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}"));
    builder.Services.AddSingleton<InvoiceQueue>();
    builder.Services.AddHostedService<InvoiceWorker>();

    using var host = builder.Build();
    await host.StartAsync();

    var queue = host.Services.GetRequiredService<InvoiceQueue>();
    await queue.Writer.WriteAsync(new InvoiceJob(
        "inv_9",
        "ten_acme",
        "user_ada",
        parentTrace.ToString(),
        parentSpan.ToString(),
        "corr_9"));

    var completed = await queue.Completed.Task;
    if (!string.Equals(completed, parentTrace.ToString(), StringComparison.Ordinal))
        throw new InvalidOperationException($"Worker trace {completed} did not continue {parentTrace}.");

    await host.StopAsync();
    Console.WriteLine("workers sample passed");
}
catch (Exception ex)
{
    Log.Fatal(ex, "Billing worker terminated during startup");
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

sealed record InvoiceJob(
    string InvoiceId,
    string TenantId,
    string UserId,
    string TraceId,
    string ParentSpanId,
    string CorrelationId);

sealed class InvoiceQueue
{
    private readonly Channel<InvoiceJob> _channel = Channel.CreateBounded<InvoiceJob>(10);

    public ChannelWriter<InvoiceJob> Writer => _channel.Writer;
    public ChannelReader<InvoiceJob> Reader => _channel.Reader;
    public TaskCompletionSource<string> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class InvoiceWorker(InvoiceQueue queue, ILogger<InvoiceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var job = await queue.Reader.ReadAsync(stoppingToken);
        var parentContext = new ActivityContext(
            ActivityTraceId.CreateFromString(job.TraceId),
            ActivitySpanId.CreateFromString(job.ParentSpanId),
            ActivityTraceFlags.Recorded,
            isRemote: true);

        using var activity = Log.Logger.StartActivity(
            ActivityKind.Consumer,
            parentContext,
            LogEventLevel.Information,
            "Send invoice {InvoiceId}",
            job.InvoiceId);
        activity.AddProperty("TenantId", job.TenantId);
        activity.AddProperty("UserId", job.UserId);
        activity.AddProperty("CorrelationId", job.CorrelationId);

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = job.TenantId,
            ["UserId"] = job.UserId,
            ["CorrelationId"] = job.CorrelationId
        }))
        {
            logger.LogInformation("Sending invoice {InvoiceId}", job.InvoiceId);
        }

        activity.Complete();
        queue.Completed.TrySetResult(activity.Activity?.TraceId.ToString() ?? job.TraceId);
    }
}
```

```text
[INF] trace=525658cbf10d096f2488b6ad03ffc43e Sending invoice inv_9 {"SourceContext": "InvoiceWorker", "TenantId": "ten_acme", "UserId": "user_ada", "CorrelationId": "corr_9"}
[INF] trace=525658cbf10d096f2488b6ad03ffc43e Send invoice inv_9 {"TenantId": "ten_acme", "UserId": "user_ada", "CorrelationId": "corr_9", "SpanStartTimestamp": "2026-12-27T14:30:18.3512221Z", "ParentSpanId": "d34b54f69b1ac228", "SpanKind": "Consumer"}
workers sample passed
```

The same hand-off is inside the [combined sample](/building-a-saas/logging/everything), where paying an invoice returns the request trace and the worker trace as the same value.

## What not to log, and what to sample

An export that logs every row at Information will cost more to store than the export is worth, and it will crowd out the warning you actually need. Log the count, the tenant, and the failures. A row that is skipped because it has no tenant is a Warning and is always kept.

Sampling applies to the high-volume Information source only. The filter in the [testing](/building-a-saas/logging/testing) sample keeps one Information event in ten from `Billing.HotPath` and keeps every Warning. Trace sampling, which decides whether a whole trace is kept, is a separate decision: `Sample.OneTraceIn()` and `Sample.Using()` on SerilogTracing's `ActivityListenerConfiguration` cover spans written through Serilog, and the [tracing page](/building-a-saas/logging/tracing#sinks-levels-and-sampling) covers how it interacts with incoming `traceparent` and with logs. OpenTelemetry sampling is described with [OpenTelemetry](/building-a-saas/12-monitoring-operations/overview#opentelemetry).

`IsEnabled` guards work that is expensive before the logger ever sees it. `[LoggerMessage]` already skips the write when the level is off. The async sink on the [sinks](/building-a-saas/logging/sinks) page keeps a slow collector off the request thread, and its drop-on-full behavior is preferable to a buffer that grows without a limit.

## Related Topics

- See [Correlation](/building-a-saas/logging/correlation)
- See [Tenants and users](/building-a-saas/logging/tenants)
- See [Testing](/building-a-saas/logging/testing)
- See [Background jobs](/building-a-saas/08-background-jobs/overview)
- See [Sinks](/building-a-saas/logging/sinks)
