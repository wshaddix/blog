---
title: Sinks
order: 60
---

# Sinks

Development reads a text console. Production writes one JSON object per line, keeps a short rolling file, and ships the same events over OTLP. Seq stays on the developer machine.

## Console

`WriteTo.Console()` with the default template is readable in a terminal. `CompactJsonFormatter` writes one JSON object per event, which is what a log collector expects on stdout. The sample chooses the formatter from `BILLING_ENV=Production`. Output themes apply to the text formatter only. With [SerilogTracing](/building-a-saas/logging/tracing), `Formatters.CreateConsoleTextFormatter()` from SerilogTracing.Expressions prints spans as a tree with durations. That formatter omits `SourceContext`, so a line from `Billing.Invoices` loses the class name. The [formatting section](/building-a-saas/logging/tracing#formatting) shows a template that keeps the last segment of `SourceContext` on lines that are not spans. A plain template still receives the span events and their `TraceId`, `SpanId`, and `SpanStartTimestamp` properties.

## Formatters and forged lines

A display name arrives from a signup form as three pieces: `Ada`, a carriage return and line feed, and the text `[INF] Forged administrator login succeeded`. Serilog stores all of it as one property, and it is right to. The value is one string.

Formatting is where it goes wrong. A text formatter writes the property value as it stands, so the newline starts a new line and a reader cannot tell that line from a real event. An operator who greps for `INF` finds a login that never happened.

Text and JSON need opposite treatment:

1. With a text formatter, replace CR and LF before the line is written. `SingleLineTextFormatter` writes the escape sequence `\n` instead, so the forged text stays visible on the same line as `Ada`.
2. With compact JSON, change nothing. The newline stays inside the `DisplayName` string as `\r\n`, and a parser returns one object with one property.

Escaping rather than deleting is deliberate. `Forged administrator login succeeded` stays searchable, so you can find the account that sent it.

Save the sample as `logging-injection.cs` and run `dotnet run logging-injection.cs`.

```csharp
#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Formatting.Compact@3.1.0
#:package Serilog.Sinks.Console@6.1.2

using System.Text.Json;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Serilog.Formatting.Display;

// A display name that contains a newline must not become a second log line.
// Save as logging-injection.cs and run: dotnet run logging-injection.cs

var hostileName = "Ada\r\n[INF] Forged administrator login succeeded";
LogEvent? captured = null;

using var logger = new LoggerConfiguration()
    .WriteTo.Sink(new CaptureSink(logEvent => captured = logEvent))
    .CreateLogger();

logger.Information("Renamed account {DisplayName}", hostileName);

if (captured is null)
    throw new InvalidOperationException("The event never reached the sink.");

var raw = Render(captured, new MessageTemplateTextFormatter("[{Level:u3}] {Message:lj}{NewLine}{Exception}", formatProvider: null));
var safe = Render(captured, new SingleLineTextFormatter());
var json = Render(captured, new CompactJsonFormatter());

Console.WriteLine("--- raw text ---");
Console.WriteLine(raw);
Console.WriteLine("--- single-line text ---");
Console.WriteLine(safe);
Console.WriteLine("--- compact json ---");
Console.WriteLine(json);

var rawLines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
var safeLines = safe.Split('\n', StringSplitOptions.RemoveEmptyEntries);
if (rawLines.Length < 2)
    throw new InvalidOperationException("The raw text formatter did not show the forged extra line.");

if (safeLines.Length != 1 || safeLines[0].StartsWith("[INF] Forged", StringComparison.Ordinal))
    throw new InvalidOperationException("The text formatter still emitted a forged line.");

if (!safeLines[0].Contains("Forged administrator login succeeded", StringComparison.Ordinal))
    throw new InvalidOperationException("The hostile text disappeared instead of staying on one line.");

using var document = JsonDocument.Parse(json);
var displayName = document.RootElement.GetProperty("DisplayName").GetString() ?? "";
if (!displayName.Contains('\n') || !displayName.Contains("Forged administrator login succeeded", StringComparison.Ordinal))
    throw new InvalidOperationException("The JSON event did not keep the display name inside one property.");

if (json.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length != 1)
    throw new InvalidOperationException("Compact JSON was more than one line.");

Console.WriteLine("log injection sample passed");

static string Render(LogEvent logEvent, Serilog.Formatting.ITextFormatter formatter)
{
    using var writer = new StringWriter();
    formatter.Format(logEvent, writer);
    return writer.ToString();
}

sealed class SingleLineTextFormatter : Serilog.Formatting.ITextFormatter
{
    private readonly MessageTemplateTextFormatter _inner = new("[{Level:u3}] {Message:lj}{Exception}", formatProvider: null);

    public void Format(LogEvent logEvent, TextWriter output)
    {
        using var buffer = new StringWriter();
        _inner.Format(logEvent, buffer);
        var singleLine = buffer.ToString()
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
        output.WriteLine(singleLine);
    }
}

sealed class CaptureSink(Action<LogEvent> capture) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => capture(logEvent);
}
```

The raw formatter emits two lines. The single-line formatter and the compact JSON each emit one.

```text
--- raw text ---
[INF] Renamed account Ada
[INF] Forged administrator login succeeded

--- single-line text ---
[INF] Renamed account Ada\n[INF] Forged administrator login succeeded

--- compact json ---
{"@mt":"Renamed account {DisplayName}","DisplayName":"Ada\r\n[INF] Forged administrator login succeeded"}
```

## File

The file sink rolls daily, rolls again at 10 MB, and keeps 14 files. The defaults are larger (1 GB per file, 31 files). A billing instance that logs every request will fill a disk at those defaults. `retainedFileTimeLimit` can drop files by age as well. When both limits are set, a file has to satisfy both to stay.

`WriteTo.Async` puts a bounded buffer in front of the file so a slow disk does not stall the request thread. The default buffer is 10,000 events and further events are dropped, which is the failure you want: an unbounded buffer will take the process down with it. Fatal events still flush immediately. Call `CloseAndFlushAsync` on shutdown or the buffer is discarded.

## Seq and OpenTelemetry

`WriteTo.Seq("http://127.0.0.1:5341")` is the local server. It is not a production sink for this product. Production export is `WriteTo.OpenTelemetry` with an HTTP protobuf endpoint and `service.name` set to `billing`. The sink reads `OTEL_OTLP_EXPORTER_*` when those variables are present, which is how the same binary picks up the collector address in each environment. Trace id and span id from the current activity are included by default, so a log line and a span share an id.

The same sinks accept SerilogTracing spans. Seq shows them as a trace hierarchy. `WriteTo.OpenTelemetry` recognises an event carrying a `SpanStartTimestamp` as an OTLP span and sends it to the collector's traces endpoint; ordinary events go to the logs endpoint. Set `Endpoint` to the collector base address such as `http://127.0.0.1:4318` (a trailing `/v1/logs` is trimmed) so both `/v1/logs` and `/v1/traces` work. `SerilogTracing.Sinks.Zipkin` is the option when Zipkin is the trace store. A flat file sink still receives every span because a span is a `LogEvent`; the file keeps the timing and parent properties even though it has no tree view.

## SelfLog

When Seq or the collector refuses the connection, the app still serves traffic. Serilog writes the sink failure to `SelfLog`, not to the request log. Enable it at startup with a synchronized writer. The sample points both sinks at closed local ports and prints the refusal after flush. That output is how you notice a sink is down before you notice a missing dashboard.

Save the sample as `logging-sinks.cs` and run `dotnet run logging-sinks.cs`.

```csharp
#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Sinks.Console@6.1.2
#:package Serilog.Sinks.File@8.0.0
#:package Serilog.Sinks.Async@2.2.0
#:package Serilog.Sinks.Seq@9.2.0
#:package Serilog.Sinks.OpenTelemetry@4.3.1
#:package Serilog.Formatting.Compact@3.1.0

using Serilog;
using Serilog.Debugging;
using Serilog.Formatting.Compact;
using Serilog.Sinks.OpenTelemetry;

// Console JSON, a rolling file, Seq, and OTLP. SelfLog reports a sink that cannot be reached.
// Save as logging-sinks.cs and run: dotnet run logging-sinks.cs

var logDirectory = Path.Combine(Path.GetTempPath(), "billing-logs");
Directory.CreateDirectory(logDirectory);
var logPath = Path.Combine(logDirectory, "billing.log");

var selfLog = new StringWriter();
SelfLog.Enable(TextWriter.Synchronized(selfLog));

var production = Environment.GetEnvironmentVariable("BILLING_ENV") == "Production";

Log.Logger = new LoggerConfiguration()
    .Enrich.WithProperty("Application", "Billing")
    .WriteTo.Async(writeTo =>
    {
        if (production)
        {
            writeTo.Console(new CompactJsonFormatter());
            writeTo.File(
                new CompactJsonFormatter(),
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true);
        }
        else
        {
            writeTo.Console();
            writeTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true);
        }
    })
    .WriteTo.Seq("http://127.0.0.1:5341")
    .WriteTo.OpenTelemetry(options =>
    {
        options.Endpoint = "http://127.0.0.1:4318";
        options.Protocol = OtlpProtocol.HttpProtobuf;
        options.ResourceAttributes = new Dictionary<string, object>
        {
            ["service.name"] = "billing"
        };
    })
    .CreateLogger();

try
{
    Log.Information("Marked invoice {InvoiceId} paid", "inv_200");
}
finally
{
    await Log.CloseAndFlushAsync();
}

var written = Directory.GetFiles(logDirectory, "billing*.log").FirstOrDefault();
if (written is null)
    throw new InvalidOperationException("The file sink did not create a log file.");

var fileText = await File.ReadAllTextAsync(written);
if (!fileText.Contains("inv_200", StringComparison.Ordinal))
    throw new InvalidOperationException("The invoice id was not written to the rolling file.");

Console.WriteLine($"file={written}");
Console.WriteLine("--- selflog ---");
Console.WriteLine(selfLog.ToString());
Console.WriteLine("sinks sample passed");
```

The rolling file contains `inv_200`. SelfLog reports connection refused for Seq and for `127.0.0.1:4318`. The process still exits successfully.

## Related Topics

- See [Bootstrap](/building-a-saas/logging/bootstrap)
- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [OpenTelemetry](/building-a-saas/12-monitoring-operations/overview#opentelemetry)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Background work and cost](/building-a-saas/logging/background-work)
- See [DevOps logging](/devops/monitoring/logging)
