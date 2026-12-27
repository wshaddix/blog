---
title: Redaction
order: 70
---

# Redaction

Redaction replaces a sensitive value with a mask such as `****` before the value is stored. A **sink** is a destination that stores log events, such as the console, a file, or a log-search service.

The safest approach is to leave secrets out of logging calls entirely. Redaction is a safety net for mistakes, not a reason to log a secret. Once a real secret reaches a sink, it may already have been copied to several places. Rotate the credential and follow your incident process; deleting one log line is not enough.

Here is the result this page works toward. The sample deliberately uses a fake secret so it can prove that the safety net works:

```csharp
logger.LogInformation(
    "Signup {@Signup}",
    new Signup("ada@example.com", "super-secret-value"));

internal sealed record Signup(string Email, string Password);
```

```text
Signup { Email: "ada@example.com", Password: "****" }
```

The email remains available for the example, but the password does not reach the sink. The steps below show how to apply that pattern in an application and how to test it.

## What stays out of logs

Decide which values your application must never store before choosing a redaction mechanism.

| Keep out of every sink | Store instead |
| --- | --- |
| Passwords, refresh tokens, API keys, connection strings | Tenant id and user id |
| Card numbers, bank identifiers, government identifiers | Invoice id, endpoint name, status code |
| `Authorization` and `Cookie` headers | Only header values on an explicit allow-list |
| Password-reset URLs | The user id the reset was issued for |
| Request bodies containing sensitive values | Nothing. Leave the body out. |

Email addresses and other personal data need a data classification and a policy too. The sample keeps `ada@example.com` in the transformed `Signup` to prove that redaction preserves approved fields. It separately classifies and masks an email passed to a `[LoggerMessage]` method.

Redaction also does not enforce tenant isolation. Never log another tenant's row: redaction can hide a value, but tenancy decides whether the event should exist at all.

## Choose the right protection

Different logging calls need different hooks. Use this table to choose the one that matches your situation.

| What you are logging | Use | Important limitation |
| --- | --- | --- |
| An object whose type you know, such as `Signup` | `Destructure.ByTransforming<T>` | Only applies to the types you name |
| A plain property such as `{Password}` | A name-based `ILogEventEnricher` | Only sees top-level properties |
| A parameter on a `[LoggerMessage]` method | A data classification and redactor | Does not run for direct Serilog calls |
| Objects that need custom matching logic | An `IDestructuringPolicy` | More code; usually an advanced option |

Start with explicit transforms for objects and the name-based enricher as a fallback. Add Microsoft logging redaction for classified `[LoggerMessage]` parameters. Use a custom destructuring policy when a transform cannot express the matching rule.

No single hook catches every shape. The complete sample registers all four so each one can be verified, but they are not interchangeable.

## 1. Redact properties on a known type

When a log template uses `{@Signup}`, Serilog **destructures** the object: it turns the object's properties into structured log properties. See [Structured logging](/building-a-saas/logging/structured-logging) for more about the `@` operator.

Add a transform where you configure `Log.Logger`, normally in `Program.cs`:

```csharp
Log.Logger = new LoggerConfiguration()
    .Destructure.ByTransforming<Signup>(signup => new
    {
        signup.Email,
        Password = "****"
    })
    // Add enrichers and sinks here.
    .CreateLogger();
```

The anonymous object is an allow-list of fields to store. It keeps `Email` and replaces `Password` with `****`. If someone later adds another property to `Signup`, that property does not automatically appear in the log.

Prefer this approach for request objects and DTOs your code owns. It is small, explicit, and easy to review.

## 2. Add a fallback for plain properties

A transform only sees an object being destructured. It cannot help with a plain argument like this one:

```csharp
logger.LogInformation("Rejected password {Password}", password);
```

An enricher runs after Serilog creates the event. This enricher checks each top-level property name and replaces values whose names contain `password`, `secret`, `token`, or `apikey`:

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
            logEvent.AddPropertyIfAbsent(
                propertyFactory.CreateProperty(property.Key, "****"));
        }
    }

    private static bool IsSecretName(string name) =>
        name.Contains("password", StringComparison.OrdinalIgnoreCase)
        || name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || name.Contains("token", StringComparison.OrdinalIgnoreCase)
        || name.Contains("apikey", StringComparison.OrdinalIgnoreCase);
}
```

Register it with the other Serilog configuration:

```csharp
.Enrich.With<SecretPropertyEnricher>()
```

This is deliberately broad so it catches a property a developer did not stop to consider. That also means it masks harmless names such as `TokenCount`. It does not inspect properties nested inside a destructured object, which is why the explicit transform is still necessary.

## 3. Redact classified LoggerMessage parameters

`Microsoft.Extensions.Compliance.Redaction` works before Serilog creates an event. You mark a `[LoggerMessage]` parameter with a classification, register a redactor for that classification, and enable redaction in the logging pipeline.

First, define the classification, its attribute, and the logging method:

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
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Password reset requested for {Email}")]
    public static partial void ResetRequested(
        Microsoft.Extensions.Logging.ILogger logger,
        [SecretData] string email);
}
```

Next, define the redactor. This one always returns `****` and never reads the original value:

```csharp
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
```

Finally, register the redactor and enable the pipeline before building the host:

```csharp
builder.Services.AddRedaction(redaction =>
    redaction.SetRedactor<MaskRedactor>(DataTaxonomy.Secret));
builder.Logging.EnableRedaction();
builder.Logging.AddSerilog(Log.Logger, dispose: false);
```

A call to `BillingLog.ResetRequested(logger, email)` now stores the mask:

```text
Password reset requested for "****"
```

### Use the logging-builder AddSerilog overload here

Two `AddSerilog` extension methods behave differently in this setup:

- `builder.Logging.AddSerilog(...)` adds Serilog to the existing Microsoft logging pipeline. The redaction wrapper remains in place, so the event contains `****`.
- `builder.Services.AddSerilog(...)`, used by the two-stage bootstrap samples, replaces the provider set. The classified value is omitted from the event rather than masked.

Both keep the secret out of the sink. The sample uses `builder.Logging.AddSerilog(...)` so its test can also prove that the mask is present.

This redactor only handles parameters marked on `[LoggerMessage]` methods. A direct call such as `Log.Warning(...)` does not pass through `ILogger`, so it skips this redactor. Keep the Serilog protections registered for those calls.

## 4. Advanced: add a custom destructuring policy

An `IDestructuringPolicy` is useful when custom code must decide whether to handle an object. This example keeps an API credential's provider and masks its key:

```csharp
sealed class ApiCredentialPolicy : IDestructuringPolicy
{
    public bool TryDestructure(
        object value,
        ILogEventPropertyValueFactory propertyValueFactory,
        out LogEventPropertyValue result)
    {
        if (value is not ApiCredential credential)
        {
            result = null!;
            return false;
        }

        result = new StructureValue(
        [
            new LogEventProperty(
                nameof(ApiCredential.Provider),
                propertyValueFactory.CreatePropertyValue(credential.Provider)),
            new LogEventProperty(nameof(ApiCredential.ApiKey), new ScalarValue("****"))
        ],
        nameof(ApiCredential));
        return true;
    }
}
```

Register it with `.Destructure.With<ApiCredentialPolicy>()`.

The `return false` is essential. Serilog uses the first policy that returns `true`. A policy that claims every object prevents later policies from running. This policy claims only `ApiCredential`; other values continue through the remaining policies and normal destructuring.

## Keep secrets out of HTTP logs

Application redaction does not make HTTP request and response logging safe by default. Review these settings separately:

- Keep `IncludeQueryInRequestPath` set to `false`. Reset tokens and API keys commonly appear in query strings.
- Leave request and response bodies out of logs.
- Write a header value only when its name is on an explicit allow-list. Apply the same rule inside `EnrichDiagnosticContext`.
- If a diagnostic session enables `HttpLogging`, also call `AddHttpLoggingRedaction` and classify `Authorization` and `Cookie` so their values are redacted.

`UseSerilogRequestLogging` writes a completion line without headers or bodies. See [Request logging](/building-a-saas/logging/request-logging) for its configuration.

## Verify that secrets never reach the sink

The [complete runnable sample](https://github.com/wshaddix/blog/blob/main/building-a-saas/logging/logging-redaction.cs) uses a collecting sink as an in-memory test destination. It logs four fake secrets, each protected by a different mechanism:

| Event | Protection | Expected result |
| --- | --- | --- |
| `Signup` | `Destructure.ByTransforming<Signup>` | Password is masked; email remains |
| `ApiCredential` | `ApiCredentialPolicy` | API key is masked; provider remains |
| Plain `{Password}` argument | `SecretPropertyEnricher` | Property value is masked |
| Classified reset email | `MaskRedactor` | Parameter is masked |

Copy `logging-redaction.cs` into a directory and run:

```bash
dotnet run logging-redaction.cs
```

The program renders every stored event and walks all property values, including values nested in structures, sequences, and dictionaries. It fails if:

1. The fake secret `super-secret-value` appears anywhere.
2. No `****` mask appears, which means the test cannot prove anything was removed.
3. `ada@example.com` disappears, which means the transform removed an approved field too.

The last check matters because dropping every field would hide the secret but also destroy useful diagnostic information.

The output includes these masked events and a success message; the sample also prints each event's properties:

```text
redaction sample passed with 4 events
EVENT Signup { Email: "ada@example.com", Password: "****" }
EVENT Stored credential ApiCredential { Provider: "stripe", ApiKey: "****" }
EVENT Rejected password "****"
EVENT Password reset requested for "****"
```

Use the same idea in application tests: log a known fake secret, inspect everything the test sink received, and fail if the original value appears.

## Limitations and troubleshooting

- **A direct Serilog call was not masked by the compliance redactor.** Direct calls skip `ILogger`; use the Serilog transform, policy, and enricher layers as well.
- **A nested property was not masked by the enricher.** The sample enricher checks only top-level property names. Give the containing type an explicit safe transform or policy.
- **A harmless property such as `TokenCount` was masked.** That is the trade-off of broad name matching. Narrow `IsSecretName` only after reviewing the property names your application uses.
- **A transformed object no longer has named properties in a file-based app.** Set `AppContext.SetSwitch("Serilog.Capturing.IsStructureValueSupported", true);` before the first Serilog call. A normal untrimmed web app leaves this switch unset; a native AOT app should avoid reflection over arbitrary objects.
- **The classified value is omitted instead of masked.** Check which `AddSerilog` overload the application uses, as described above.

These hooks reduce the chance of an accident; they do not replace careful logging call sites, data classification, tenant isolation, or incident response.

## Implementation checklist

1. Secrets and sensitive request bodies are left out of logging calls by design.
2. Each logged DTO has an explicit allow-listed shape instead of logging every property.
3. The name-based enricher is registered as a fallback for plain properties.
4. Every classified `[LoggerMessage]` parameter has a matching registered redactor.
5. Direct Serilog calls still pass through the Serilog protections.
6. Query strings and unapproved headers stay out of HTTP logs.
7. A test proves a known fake secret is absent, masks are present, and approved fields remain.

## Related Topics

- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)
- See [Structured logging](/building-a-saas/logging/structured-logging)
- See [Request logging](/building-a-saas/logging/request-logging)
- See [Secrets](/csharp/security/secrets)
- See [Testing](/building-a-saas/logging/testing)
