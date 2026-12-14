#:sdk Microsoft.NET.Sdk.Worker
#:package Microsoft.Extensions.Hosting@10.0.16
#:package Serilog.Extensions.Hosting@11.0.1
#:package Serilog.Sinks.Console@6.1.2
#:package Microsoft.Extensions.Telemetry@11.1.0
#:package System.Text.Json@11.0.1

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Context;
using Serilog.Events;

// Message templates, destructuring, scopes, and LoggerMessage.
// Save as logging-structured.cs and run: dotnet run logging-structured.cs

// File-based apps and trimmed publishes turn reflection-based destructuring off.
// Opt in before the first Serilog type is used. A normal untrimmed web app leaves this unset.
AppContext.SetSwitch("Serilog.Capturing.IsStructureValueSupported", true);

var events = new List<LogEvent>();

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate: "[{Level:u3}] {Message:lj} {Properties:j}{NewLine}")
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

var invoiceId = "inv_100";
Log.Information("Marked invoice {InvoiceId} paid", invoiceId);

var invoice = new Invoice(invoiceId, 42.50m, "net-30");
Log.Information("Loaded invoice {@Invoice}", invoice);
Log.Information("Loaded invoice text {$Invoice}", invoice);

using (LogContext.PushProperty("TenantId", "ten_acme"))
using (LogContext.PushProperty("UserId", "user_ada"))
{
    Log.Information("Queued the receipt email");
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSerilog(Log.Logger, dispose: false);
using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Billing.Invoices");

if (logger.IsEnabled(LogLevel.Debug))
    logger.LogDebug("Invoice payload dump is enabled");

BillingLog.InvoicePaid(logger, invoiceId, 42.50m);
BillingLog.InvoiceLoaded(logger, invoice);

await Log.CloseAndFlushAsync();

if (events[1].Properties["Invoice"] is not StructureValue)
    throw new InvalidOperationException("@ did not destructure the invoice.");

if (events[2].Properties["Invoice"] is not ScalarValue)
    throw new InvalidOperationException("$ did not keep the invoice as text.");

var rendered = string.Join('\n', events.Select(logEvent =>
{
    using var writer = new StringWriter();
    logEvent.RenderMessage(writer);
    return writer.ToString();
}));

if (!rendered.Contains("inv_100", StringComparison.Ordinal))
    throw new InvalidOperationException("The invoice id never reached the sink.");

if (rendered.Contains("Marked invoice inv_100 paid", StringComparison.Ordinal)
    && events.Any(logEvent => logEvent.MessageTemplate.Text.Contains("inv_100", StringComparison.Ordinal)))
    throw new InvalidOperationException("The invoice id was baked into a message template.");

Console.WriteLine("structured logging sample passed");

internal sealed record Invoice(string InvoiceId, decimal Amount, string Terms)
{
    public override string ToString() => $"{InvoiceId} for {Amount:0.00} ({Terms})";
}

static partial class BillingLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Marked invoice {InvoiceId} paid for {Amount}")]
    public static partial void InvoicePaid(Microsoft.Extensions.Logging.ILogger logger, string invoiceId, decimal amount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Loaded invoice")]
    public static partial void InvoiceLoaded(
        Microsoft.Extensions.Logging.ILogger logger,
        [LogProperties] Invoice invoice);
}

sealed class CollectingSink(List<Serilog.Events.LogEvent> events) : Serilog.Core.ILogEventSink
{
    public void Emit(Serilog.Events.LogEvent logEvent) => events.Add(logEvent);
}
