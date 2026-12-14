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
