---
title: Redaction
order: 80
---

# Redaction and log injection

A value that reaches a sink is copied into every store behind that sink. The billing API treats removal of secrets as a test, not a convention.

## Values that stay out of the log

Passwords, refresh tokens, API keys, connection strings, card numbers, bank identifiers, and government identifiers stay out. So do `Authorization` and `Cookie` headers, password-reset URLs, and request bodies that contain any of those. A tenant id and a user id are stored. An email address is stored only when it has been classified and redacted. Another tenant's row is not stored at all.

Request logging leaves the query string off the path. If `HttpLogging` is enabled for a diagnostic session, `AddHttpLoggingRedaction` classifies `Authorization` and `Cookie`, and the allow-list is the only headers whose values are written. The completion line from `UseSerilogRequestLogging` does not include headers. Do not add them in `EnrichDiagnosticContext` unless the name is on that allow-list.

## Three Serilog gates, then the compliance redactor

They run at different points, and each one catches a different mistake.

`Destructure.ByTransforming<Signup>` rebuilds a signup as email plus a masked password before the event is stored. An `IDestructuringPolicy` does the same for an API credential: the provider name is kept, the key is replaced. An enricher then walks top-level properties whose names contain `password`, `secret`, `token`, or `apikey` and replaces the value. That enricher is the backstop for `LogInformation("Rejected password {Password}", password)`, where the secret was never inside an object.

`Filter.ByExcluding` from Serilog.Expressions drops an event. Use it for health paths, not for secrets. Dropping an entire signup event because it had a password also drops the email you needed. Mask the property and keep the event.

Microsoft.Extensions.Compliance.Redaction classifies a value and redacts it inside the logging call, before Serilog sees it. A `[LoggerMessage]` parameter marked with a `DataClassificationAttribute` is handed to the redactor registered for that classification. `EnableRedaction()` turns that path on. `ILoggingBuilder.AddSerilog` keeps the wrapper, so the stored property is the mask. `IServiceCollection.AddSerilog`, which the two-stage bootstrap uses, replaces the provider. In that arrangement the classified value is omitted rather than masked, which still keeps the secret out of the sink. The sample below uses the logging-builder registration so the test can see `****`.

The direct `Log.Information` API does not consult the compliance redactor. The destructuring policy and the enricher are what cover those calls. Use both.

File-based apps disable reflection-based destructuring until `Serilog.Capturing.IsStructureValueSupported` is set true. The sample opts in so the transformed objects are stored as structures. The policies themselves do not need that switch.

## A test that fails when the secret is stored

The secret is the literal `super-secret-value`. The sample logs a signup, a credential, a scalar password, and a classified email. It then renders every stored event and walks every property. The process throws if that text contains the secret, if the mask is missing, or if the email address was removed along with the password.

Save the sample as `logging-redaction.cs` and run `dotnet run logging-redaction.cs`.

```csharp
#:sdk Microsoft.NET.Sdk.Worker
#:package Microsoft.Extensions.Hosting@10.0.16
#:package Serilog.Extensions.Hosting@11.0.1
#:package Microsoft.Extensions.Compliance.Redaction@11.1.0
#:package Microsoft.Extensions.Telemetry@11.1.0
#:package System.Text.Json@11.0.1

using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;

// Proves a known secret never reaches the sink.
// Save as logging-redaction.cs and run: dotnet run logging-redaction.cs

AppContext.SetSwitch("Serilog.Capturing.IsStructureValueSupported", true);

const string Secret = "super-secret-value";
var events = new List<LogEvent>();

Log.Logger = new LoggerConfiguration()
    .Destructure.ByTransforming<Signup>(signup => new { signup.Email, Password = "****" })
    .Destructure.With<ApiCredentialPolicy>()
    .Enrich.With<SecretPropertyEnricher>()
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddRedaction(redaction =>
    redaction.SetRedactor<MaskRedactor>(DataTaxonomy.Secret));
builder.Logging.EnableRedaction();
builder.Logging.AddSerilog(Log.Logger, dispose: false);

using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Billing.Accounts");

logger.LogInformation("Signup {@Signup}", new Signup("ada@example.com", Secret));
logger.LogInformation("Stored credential {@Credential}", new ApiCredential("stripe", Secret));
logger.LogInformation("Rejected password {Password}", Secret);
BillingLog.ResetRequested(logger, Secret);

await Log.CloseAndFlushAsync();

var captured = new StringBuilder();
foreach (var logEvent in events)
{
    using var writer = new StringWriter();
    logEvent.RenderMessage(writer);
    captured.Append(writer);
    foreach (var property in logEvent.Properties.Values)
        Walk(property, captured);
}

var text = captured.ToString();
if (text.Contains(Secret, StringComparison.Ordinal))
    throw new InvalidOperationException("The secret reached the sink.");

if (!text.Contains("****", StringComparison.Ordinal))
    throw new InvalidOperationException("Redaction left no mask, so the test cannot see that a value was removed.");

if (!text.Contains("ada@example.com", StringComparison.Ordinal))
    throw new InvalidOperationException("A non-secret field was removed.");

Console.WriteLine($"redaction sample passed with {events.Count} events");
foreach (var logEvent in events)
{
    using var writer = new StringWriter();
    logEvent.RenderMessage(writer);
    Console.WriteLine("EVENT " + writer);
    foreach (var property in logEvent.Properties)
        Console.WriteLine($"  {property.Key} = {property.Value}");
}

static void Walk(LogEventPropertyValue value, StringBuilder captured)
{
    switch (value)
    {
        case ScalarValue scalar:
            captured.Append(scalar.Value);
            break;
        case SequenceValue sequence:
            foreach (var element in sequence.Elements)
                Walk(element, captured);
            break;
        case StructureValue structure:
            foreach (var property in structure.Properties)
                Walk(property.Value, captured);
            break;
        case DictionaryValue dictionary:
            foreach (var element in dictionary.Elements)
                Walk(element.Value, captured);
            break;
    }
}

internal sealed record Signup(string Email, string Password);
internal sealed record ApiCredential(string Provider, string ApiKey);

static class DataTaxonomy
{
    public static DataClassification Secret => new("Billing", nameof(Secret));
}

sealed class SecretDataAttribute : DataClassificationAttribute
{
    public SecretDataAttribute() : base(DataTaxonomy.Secret) { }
}

static partial class BillingLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Password reset requested for {Email}")]
    public static partial void ResetRequested(Microsoft.Extensions.Logging.ILogger logger, [SecretData] string email);
}

sealed class MaskRedactor : Redactor
{
    private const string Mask = "****";

    public override int GetRedactedLength(ReadOnlySpan<char> input) => Mask.Length;

    public override int Redact(ReadOnlySpan<char> source, Span<char> destination)
    {
        Mask.AsSpan().CopyTo(destination);
        return Mask.Length;
    }
}

sealed class ApiCredentialPolicy : IDestructuringPolicy
{
    public bool TryDestructure(object value, ILogEventPropertyValueFactory propertyValueFactory, out LogEventPropertyValue result)
    {
        if (value is not ApiCredential credential)
        {
            result = null!;
            return false;
        }

        result = new StructureValue(
        [
            new LogEventProperty(nameof(ApiCredential.Provider), propertyValueFactory.CreatePropertyValue(credential.Provider)),
            new LogEventProperty(nameof(ApiCredential.ApiKey), new ScalarValue("****"))
        ],
        nameof(ApiCredential));
        return true;
    }
}

sealed class SecretPropertyEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var property in logEvent.Properties.ToArray())
        {
            if (!IsSecretName(property.Key))
                continue;

            logEvent.RemovePropertyIfPresent(property.Key);
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(property.Key, "****"));
        }
    }

    private static bool IsSecretName(string name) =>
        name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("apikey", StringComparison.OrdinalIgnoreCase);
}

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}
```

```text
EVENT Signup { Email: "ada@example.com", Password: "****" }
EVENT Stored credential ApiCredential { Provider: "stripe", ApiKey: "****" }
EVENT Rejected password "****"
EVENT Password reset requested for "****"
redaction sample passed with 4 events
```

## Log injection

A display name of `Ada`, a newline, and `[INF] Forged administrator login succeeded` is one property. A text formatter that writes the raw message prints a second line that looks like a real event. Compact JSON keeps the newline inside the `DisplayName` string, so a parser sees one object. A text sink needs a formatter that replaces CR and LF in the rendered output before it writes the line. The property value is unchanged for the JSON sink. The text sink is the one that refuses to emit a raw break.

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

## Related Topics

- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)
- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [Request logging](/building-a-saas/logging/request-logging)
- See [Secrets](/csharp/security/secrets)
- See [Testing](/building-a-saas/logging/testing)
