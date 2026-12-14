#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Sinks.Console@6.1.2

using Serilog;
using Serilog.Core;
using Serilog.Events;

// Checks that level overrides and a sampling filter keep the events we expect.
// Save as logging-testing.cs and run: dotnet run logging-testing.cs

var events = new List<LogEvent>();
var hotPathEvents = 0;

using var logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Sample.Framework", LogEventLevel.Warning)
    .Filter.ByExcluding(logEvent =>
    {
        if (logEvent.Level >= LogEventLevel.Warning)
            return false;

        if (!IsSource(logEvent, "Billing.HotPath"))
            return false;

        var index = Interlocked.Increment(ref hotPathEvents);
        return index % 10 != 0;
    })
    .WriteTo.Console()
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

var framework = logger.ForContext<Sample.Framework.RequestLog>();
var invoices = logger.ForContext<Billing.Invoices.InvoiceLog>();
var hotPath = logger.ForContext<Billing.HotPath.Export>();

framework.Debug("Request starting");
framework.Warning("Request reached an unusual status");
invoices.Debug("Loaded the invoice row");
invoices.Information("Marked invoice {InvoiceId} paid", "inv_1");

for (var i = 0; i < 20; i++)
    hotPath.Information("Exported row {Row}", i);

hotPath.Warning("Export skipped a row with no tenant");

var messages = events.Select(Render).ToArray();

if (messages.Any(message => message.Contains("Request starting", StringComparison.Ordinal)))
    throw new InvalidOperationException("A framework debug event was stored.");

if (messages.Any(message => message.Contains("Loaded the invoice row", StringComparison.Ordinal)))
    throw new InvalidOperationException("An application debug event was stored.");

if (!messages.Any(message => message.Contains("inv_1", StringComparison.Ordinal)))
    throw new InvalidOperationException("The invoice event was dropped.");

if (!messages.Any(message => message.Contains("unusual status", StringComparison.Ordinal)))
    throw new InvalidOperationException("A framework warning was dropped.");

var exported = messages.Count(message => message.Contains("Exported row", StringComparison.Ordinal));
if (exported != 2)
    throw new InvalidOperationException($"Expected 2 sampled export rows, stored {exported}.");

if (!messages.Any(message => message.Contains("skipped a row", StringComparison.Ordinal)))
    throw new InvalidOperationException("A warning on the sampled source was dropped.");

if (!invoices.IsEnabled(LogEventLevel.Information) || invoices.IsEnabled(LogEventLevel.Debug))
    throw new InvalidOperationException("Information should be enabled and Debug should be disabled.");

Console.WriteLine($"testing sample passed with {events.Count} stored events");

static bool IsSource(LogEvent logEvent, string prefix) =>
    logEvent.Properties.TryGetValue("SourceContext", out var value)
    && value.ToString().Contains(prefix, StringComparison.Ordinal);

static string Render(LogEvent logEvent)
{
    using var writer = new StringWriter();
    logEvent.RenderMessage(writer);
    return writer.ToString();
}

namespace Sample.Framework
{
    sealed class RequestLog;
}

namespace Billing.Invoices
{
    sealed class InvoiceLog;
}

namespace Billing.HotPath
{
    sealed class Export;
}

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}
