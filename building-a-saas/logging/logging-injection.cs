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

if (safeLines.Length != 1 || safeLines[0].Contains("[INF] Forged", StringComparison.Ordinal) && safeLines[0].StartsWith("[INF] Forged", StringComparison.Ordinal))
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
