---
title: Structured logging
order: 70
---

# Structured logging

The message template is the contract. The values ride alongside it, so a search for `InvoiceId = inv_100` still works after the sentence changes.

## Templates, not interpolation

`Log.Information("Marked invoice {InvoiceId} paid", invoiceId)` stores the template `Marked invoice {InvoiceId} paid` and a property `InvoiceId`. Interpolating the id into the string stores a new template for every invoice. The sink cannot group them, and a secret that was concatenated in cannot be removed later because it is part of the template text.

Property names are PascalCase and they match the domain: `InvoiceId`, `TenantId`, `UserId`, `TraceId`, `CorrelationId`. The same name means the same thing on the request, the worker, and the outbound call.

## Destructuring and stringification

`{@Invoice}` stores the object's properties. `{$Invoice}` stores `ToString()`. A scalar such as a string or a number is stored as itself with neither operator. Destructuring is what you want for an invoice id, an amount, and terms. Stringification is what you want when the only stable representation is the text you already control.

File-based apps and trimmed publishes set the switch `Serilog.Capturing.IsStructureValueSupported` to false, which makes `{@Invoice}` fall back to `ToString()`. The sample turns the switch back on before the first Serilog call so the example shows a structure. A native AOT build should leave the switch off and use `Destructure.ByTransforming<T>` for the few types it intends to store. Reflection over arbitrary objects is what the trimmer cannot follow. That policy is on the [redaction](/building-a-saas/logging/redaction) page, where it also drops secrets.

## LoggerMessage, scopes, and levels

`[LoggerMessage]` generates a method that checks the level, skips the allocation when the level is disabled, and keeps the template. `[LogProperties]` on an object parameter lifts that object's public properties into the event (`invoice.InvoiceId`, `invoice.Amount`). Use it on a hot path. A direct `LogInformation` call is fine for an occasional business event.

`LogContext.PushProperty` and `ILogger.BeginScope` with a dictionary do the same job when `FromLogContext` is enabled. Push `TenantId` and `UserId` at the edge. Do not pass them as arguments on every call in between.

`IsEnabled` is the check in front of work that is expensive even to describe, such as rendering a whole invoice graph. The level check inside `Log.Information` is cheap. The work you do to build the argument is not. Leave Debug off in production. Information is the business event. Warning is a degraded but finished operation. Error is a failure. Fatal is a process that cannot continue.

Save the sample as `logging-structured.cs` and run `dotnet run logging-structured.cs`.

```csharp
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
```

```text
[INF] Marked invoice inv_100 paid
[INF] Loaded invoice {"InvoiceId": "inv_100", "Amount": 42.50, "Terms": "net-30", "$type": "Invoice"}
[INF] Loaded invoice text inv_100 for 42.50 (net-30)
[INF] Queued the receipt email {"UserId": "user_ada", "TenantId": "ten_acme"}
[INF] Loaded invoice {"invoice.Terms": "net-30", "invoice.Amount": 42.50, "invoice.InvoiceId": "inv_100"}
structured logging sample passed
```

The second line is `{@Invoice}`. The third is `{$Invoice}` and uses the type's `ToString()`. The last line is `[LogProperties]`.

## Related Topics

- See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Testing](/building-a-saas/logging/testing)
- See [Platform logging](/csharp/platform/logging)
