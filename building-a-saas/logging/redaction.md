---
title: Redaction
order: 70
---

# Redaction

A secret that reaches a sink has already been copied. The console buffer keeps it, the file sink writes it, the collector indexes it, and the search cluster keeps a replica. By then the fix is not deleting the line. It is rotating the credential and writing the incident up.

This page starts with the values that never belong in a log, maps where each hook runs, and splits the masking between Serilog and Microsoft logging. It ends with a sample that fails if a secret reaches the sink.

## What never belongs in a log

Decide the list before you choose a mechanism. Every hook later on this page is a way to enforce the list, and none of them is a reason to log the value in the first place.

| Keep out of every sink | Store instead |
| --- | --- |
| Passwords, refresh tokens, API keys, connection strings | Tenant id and user id |
| Card numbers, bank identifiers, government identifiers | Invoice id, endpoint name, status code |
| `Authorization` and `Cookie` headers | Header values that are on the allow-list |
| Password-reset URLs | The user id the reset was issued for |
| Request bodies that contain any of the above | Nothing. Leave the body out. |

Two rules go with that table. An email address is stored only after you classify it and redact it; the Microsoft logging section below shows how. And another tenant's row is never logged at all, because redaction hides a value while tenancy decides whether the event should exist.

## What shows up in a log

Most secrets reach a log without anyone typing them. A reset token sits in a query string, a bearer token sits in an `Authorization` header, and a card number sits in a request body. Each surface has its own rule.

Request logging already leaves the query string off the path, since reset tokens and API keys turn up there. `IncludeQueryInRequestPath` stays `false`, because the path is enough to find the route. The [request logging](/building-a-saas/logging/request-logging) page covers the rest of the completion line.

A diagnostic session may turn on `HttpLogging`, which does write headers and bodies. When it does, two things have to be true:

1. `AddHttpLoggingRedaction` is called, so `Authorization` and `Cookie` are classified and their values are redacted.
2. A header value is written only when its name is on the allow-list.

A request body is not on that list at all, so it stays out. The completion line from `UseSerilogRequestLogging` leaves headers out entirely. The same rule applies inside `EnrichDiagnosticContext`: add a header only when its name is on that allow-list. A header that is not on the list stays out, even when it looks harmless today.

## Where each hook runs

A Serilog event passes through four stages, and a secret can be caught at any of them. The hooks are not interchangeable. Each one sees a different shape of value, which is why the sample registers all of them.

| Stage | Hook | Catches | Misses |
| --- | --- | --- | --- |
| The logging call | A `[LoggerMessage]` parameter with a classification, plus `EnableRedaction()` | The parameters you marked | `Log.Information` and every other direct Serilog call |
| Destructuring | `Destructure.ByTransforming<T>` | Objects of a type named at startup | Scalars, and types you did not name |
| Destructuring | `IDestructuringPolicy` | Any object the policy decides to match | Scalars |
| After the event exists | `ILogEventEnricher` | Top-level properties, matched by name | Properties nested inside a structure |

The table is ordered by when each hook runs, and the next two sections take it in that order: Serilog first, then Microsoft. The first row is the only one that works before Serilog holds a value. The rest operate on values Serilog has already accepted, which is why they can mask a secret but cannot stop the argument from being passed.

## Serilog redaction

Destructuring is how Serilog turns an object into named properties, and that is the moment to decide which properties are allowed to exist. Three hooks cover the three shapes a secret usually takes.

These hooks see every event Serilog builds, including a direct `Log.Information` call. The compliance redactor in the next section covers the one path that runs earlier, before the event exists.

```csharp
Log.Logger = new LoggerConfiguration()
    .Destructure.ByTransforming<Signup>(signup => new { signup.Email, Password = "****" })
    .Destructure.With<ApiCredentialPolicy>()
    .Enrich.With<SecretPropertyEnricher>()
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();
```

The three are ordered by how much the logger knows at configuration time: a type you can name, a type a policy can match, and a bare scalar with no type at all.

### 1. Transform a specific type

`Destructure.ByTransforming<Signup>` runs when Serilog destructures a `Signup`. The callback returns the shape to store, so the transform keeps the email and replaces the password with `****`.

The type is named when the logger is configured. That makes this the smallest hook to write, and it limits it to types your own code owns and can name in that spot.

### 2. Destructuring policy

An `IDestructuringPolicy` does the same job for a type that is easier to match while the event is being built. `ApiCredentialPolicy` keeps the provider name and replaces the API key.

```csharp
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
```

The `return false` matters here. Serilog consults the policies in order and takes the first one that returns `true`, so a policy that claims every object quietly switches off the ones registered after it. Only `ApiCredential` is claimed here. Everything else falls through to the next policy, and finally to reflection.

### 3. LogEvent enrichment

An enricher runs after the event exists, which is what lets it match a property by name. That matters when a secret is a plain argument, with no object around it:

```csharp
logger.LogInformation("Rejected password {Password}", password);
```

Steps 1 and 2 only ever see objects, so neither one touches that call. `SecretPropertyEnricher` walks the top-level properties, and when a name contains `password`, `secret`, `token`, or `apikey`, the value is replaced with `****`.

```csharp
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
```

The name matching is blunt on purpose. It catches the argument a developer did not stop to think about, and it costs one pass over a handful of properties. The trade-off is that a harmless name such as `TokenCount` is masked too.

### Why all three

No single hook covers all three shapes. `ByTransforming` needs the type at configuration time, a policy needs an object to match, and the enricher only looks at the top level. With all three registered, a new call site still deserves a review, but the common mistakes are caught before anyone reads the logs.

### Turn on structure values

A file-based app turns reflection-based destructuring off until you set `Serilog.Capturing.IsStructureValueSupported` to `true`. The destructuring policies still run with the switch off. What changes is whether the result is stored as a structure, so set the switch, as the sample does, when you want the transformed objects to keep their property names.

## Microsoft logging redaction

`Microsoft.Extensions.Compliance.Redaction` works from the other end. You tag the value where it enters the application, and the redactor runs inside the logging call, before Serilog builds the event. What reaches the sink is the mask, not the secret.

It is a second layer, not a replacement. This path only sees parameters you marked on a `[LoggerMessage]` method, and the Serilog hooks above see everything else that reaches an event. Register both.

### Wire it up

1. Mark a `[LoggerMessage]` parameter with a `DataClassificationAttribute`.
2. Register a redactor for that classification with `AddRedaction`.
3. Call `EnableRedaction()` so the logging pipeline applies it.

```csharp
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
```

The generator hands a marked parameter to the redactor registered for its classification. `MaskRedactor` writes `****` and never reads the input, which puts the decision in one place instead of at every call site.

### The two `AddSerilog` overloads

Two extension methods share the name, and they behave differently here.

- `builder.Logging.AddSerilog(...)` adds Serilog as a provider to the pipeline that is already there. The redaction wrapper survives, so the property stored in the event is the mask, `****`.
- `builder.Services.AddSerilog(...)` is what the two-stage bootstrap uses. It replaces the provider set, and the classified value is left out of the event instead of being masked.

Both keep the secret out of the sink, so either one satisfies the security requirement. Only the first one lets a test assert that `****` is present. The sample calls the logging-builder overload for that reason.

### Direct Serilog calls skip the redactor

`Log.Information` does not go through `ILogger`, so the compliance redactor never runs for it. The destructuring policy and the name-based enricher from the Serilog section cover those calls. Keep both registered even when every call site uses `[LoggerMessage]`, because the next `Log.Warning` in a catch block will not carry a classification.

## A test that fails when the secret is stored

The sample uses the literal `super-secret-value` so the assertion can search for it. Four values are logged, one for each mask:

1. A signup, so `Destructure.ByTransforming<Signup>` masks the password and keeps the email.
2. An API credential, so `ApiCredentialPolicy` masks the key and keeps the provider.
3. A scalar password, so `SecretPropertyEnricher` masks the property.
4. A classified email, so the compliance redactor masks the parameter.

The program then renders every stored event and walks every property, including values nested in structures, sequences, and dictionaries. It throws when:

- The rendered text contains the secret.
- No `****` is present, which would mean the test cannot tell that anything was removed.
- `ada@example.com` is gone, which would mean the transform dropped a field it was supposed to keep.

The third check catches a transform that removes too much: it drops the email along with the password, passes the first two checks, and fails this one.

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

## Related Topics

- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)
- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [Request logging](/building-a-saas/logging/request-logging)
- See [Secrets](/csharp/security/secrets)
- See [Testing](/building-a-saas/logging/testing)
