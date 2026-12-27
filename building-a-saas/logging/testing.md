---
title: Testing
order: 30
---

# Testing logging

A level override that looks right in a sample can still store every framework debug line. The check is a sink that keeps the events in a list.

## What the test stores

The logger under test writes to the console and to a collecting sink. The minimum level is Information. `Sample.Framework` is overridden to Warning, which is the same mechanism as overriding `Microsoft.AspNetCore`: the source context is the full name of the type passed to `ForContext<T>()`, and the longest matching prefix wins.

The test then writes:

- A debug event from `Sample.Framework`. It must be absent.
- A warning from that same source. It must be present.
- A debug event from the invoice source. It must be absent.
- An information event that names `inv_1`. It must be present.
- Twenty information events from `Billing.HotPath`, and one warning. Two of the information events are kept (every tenth). The warning is kept.

`IsEnabled` is checked directly: Information is on, Debug is off. That is the guard to put in front of an expensive argument.

The redaction test on the [redaction](/building-a-saas/logging/redaction) page is the other half. This page proves the pipeline kept and dropped the right levels. That page proves a known secret never appears in a stored event.

Save the sample as `logging-testing.cs` and run `dotnet run logging-testing.cs`.

```csharp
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
```

```text
[23:09:13 WRN] Request reached an unusual status
[23:09:13 INF] Marked invoice inv_1 paid
[23:09:13 INF] Exported row 9
[23:09:13 INF] Exported row 19
[23:09:13 WRN] Export skipped a row with no tenant
testing sample passed with 5 stored events
```

## Testing spans

The same collecting sink tests tracing. A span is a stored event whose `Properties` contain `SpanStartTimestamp`; the event's `TraceId` and `SpanId` are the trace and span ids, and `Properties["ParentSpanId"]` links it to its parent. [tracing-basics.cs](https://github.com/wshaddix/blog/blob/main/building-a-saas/logging/tracing-basics.cs) asserts that a manual `StartActivity` span, a custom `ActivitySource` span, and a nested logger span form one chain and carry their tags. [tracing-aspnet.cs](https://github.com/wshaddix/blog/blob/main/building-a-saas/logging/tracing-aspnet.cs) asserts incoming `traceparent` behaviour, the health filter, the 500 error span, and tenant tags on the request span. Both run as single-file programs and fail with an exception if a link or property is missing.

With SerilogTracing, a sampling check also proves that a suppressed trace still records the ordinary log event with its ids while omitting the span. The [tracing page](/building-a-saas/logging/tracing#sinks-levels-and-sampling) covers `Sample.OneTraceIn()` and `PostSamplingFilter`.

## Related Topics

- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Background work and cost](/building-a-saas/logging/background-work)
- See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core)
- See [Testing strategy](/building-a-saas/10-testing-strategy/overview)
