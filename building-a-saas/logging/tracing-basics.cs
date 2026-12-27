#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Sinks.Console@6.1.2
#:package SerilogTracing@2.5.1
#:package SerilogTracing.Expressions@2.5.1

using System.Diagnostics;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SerilogTracing;
using SerilogTracing.Expressions;

// SerilogTracing setup, a manual span, a custom ActivitySource child span, and a check of the trace.
// Save as tracing-basics.cs and run: dotnet run tracing-basics.cs

var events = new List<LogEvent>();

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(Formatters.CreateConsoleTextFormatter())
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

using var listener = new ActivityListenerConfiguration()
    .TraceToSharedLogger();

using (var checkout = Log.Logger.StartActivity("Checkout {OrderId}", "ord_42"))
{
    checkout.AddProperty("TenantId", "ten_acme");

    using (var price = BillingTelemetry.ActivitySource.StartActivity("Price order"))
    {
        price?.SetTag("OrderId", "ord_42");
        Log.Information("Priced order {OrderId}", "ord_42");

        using (var audit = Log.Logger.StartActivity("Write audit {AuditId}", "audit_1"))
        {
            audit.Complete();
        }
    }

    checkout.Complete();
}

await Log.CloseAndFlushAsync();

var spans = events.Where(IsSpan).ToArray();
var checkoutSpan = spans.Single(e => e.MessageTemplate.Text == "Checkout {OrderId}");
var priceSpan = spans.Single(e => e.MessageTemplate.Text == "Price order");
var auditSpan = spans.Single(e => e.MessageTemplate.Text == "Write audit {AuditId}");
var pricedLog = events.Single(e => !IsSpan(e) && e.MessageTemplate.Text == "Priced order {OrderId}");

if (checkoutSpan.Properties.ContainsKey("ParentSpanId"))
    throw new InvalidOperationException("The checkout span should be the root span.");

if (priceSpan.Properties["ParentSpanId"].ToString() != checkoutSpan.SpanId.ToString())
    throw new InvalidOperationException("The price span is not a child of the checkout span.");

if (auditSpan.Properties["ParentSpanId"].ToString() != priceSpan.SpanId.ToString())
    throw new InvalidOperationException("The audit span is not a child of the price span.");

if (pricedLog.TraceId != checkoutSpan.TraceId || pricedLog.SpanId != priceSpan.SpanId)
    throw new InvalidOperationException("The log inside the price span did not carry its trace and span id.");

if (Scalar(checkoutSpan, "TenantId") != "ten_acme" || Scalar(priceSpan, "OrderId") != "ord_42")
    throw new InvalidOperationException("Span properties did not reach the collecting sink.");

Console.WriteLine($"basics sample passed with {spans.Length} spans on trace {checkoutSpan.TraceId}");

static bool IsSpan(LogEvent logEvent) =>
    logEvent.Properties.ContainsKey("SpanStartTimestamp");

static string Scalar(LogEvent logEvent, string name) =>
    logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } scalar }
        ? scalar.ToString() ?? ""
        : "";

static class BillingTelemetry
{
    public static ActivitySource ActivitySource { get; } = new("Billing.Custom");
}

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}
