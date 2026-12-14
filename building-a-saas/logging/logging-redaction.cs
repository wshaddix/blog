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
