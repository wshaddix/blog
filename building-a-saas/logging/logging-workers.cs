#:sdk Microsoft.NET.Sdk.Worker
#:package Microsoft.Extensions.Hosting@10.0.16
#:package Serilog.Extensions.Hosting@11.0.1
#:package Serilog.Sinks.Console@6.1.2

using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Serilog;

// A hosted worker continues the trace and tenant that were current when the job was queued.
// Save as logging-workers.cs and run: dotnet run logging-workers.cs

var parentTrace = ActivityTraceId.CreateRandom();
var parentSpan = ActivitySpanId.CreateRandom();

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Level:u3}] trace={TraceId} {Message:lj} {Properties:j}{NewLine}")
    .CreateBootstrapLogger();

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

        queue.Completed.TrySetResult(activity.TraceId.ToString());
    }
}
