---
title: Sinks
order: 90
---

# Sinks

Development reads a text console. Production writes one JSON object per line, keeps a short rolling file, and ships the same events over OTLP. Seq stays on the developer machine.

## Console

`WriteTo.Console()` with the default template is readable in a terminal. `CompactJsonFormatter` writes one JSON object per event, which is what a log collector expects on stdout. The sample chooses the formatter from `BILLING_ENV=Production`. Output themes apply to the text formatter only.

## File

The file sink rolls daily, rolls again at 10 MB, and keeps 14 files. The defaults are larger (1 GB per file, 31 files). A billing instance that logs every request will fill a disk at those defaults. `retainedFileTimeLimit` can drop files by age as well. When both limits are set, a file has to satisfy both to stay.

`WriteTo.Async` puts a bounded buffer in front of the file so a slow disk does not stall the request thread. The default buffer is 10,000 events and further events are dropped, which is the failure you want: an unbounded buffer will take the process down with it. Fatal events still flush immediately. Call `CloseAndFlushAsync` on shutdown or the buffer is discarded.

## Seq and OpenTelemetry

`WriteTo.Seq("http://127.0.0.1:5341")` is the local server. It is not a production sink for this product. Production export is `WriteTo.OpenTelemetry` with an HTTP protobuf endpoint and `service.name` set to `billing`. The sink reads `OTEL_OTLP_EXPORTER_*` when those variables are present, which is how the same binary picks up the collector address in each environment. Trace id and span id from the current activity are included by default, so a log line and a span share an id.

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
        options.Endpoint = "http://127.0.0.1:4318/v1/logs";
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
- See [OpenTelemetry](/building-a-saas/12-monitoring-operations/overview#opentelemetry)
- See [Background work and cost](/building-a-saas/logging/background-work)
- See [DevOps logging](/devops/monitoring/logging)
