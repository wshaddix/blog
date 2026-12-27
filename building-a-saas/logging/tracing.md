---
title: SerilogTracing
order: 95
---

# Tracing with SerilogTracing

A request line tells you what happened. A trace tells you where the time went. SerilogTracing writes .NET `Activity` spans through the same Serilog pipeline and sinks as the rest of the billing API, so a log line and the request that produced it carry the same trace id.

## What SerilogTracing adds

SerilogTracing connects two things that are already in the process:

- `System.Diagnostics.Activity` and `ActivitySource`, which ASP.NET Core, `HttpClient`, Npgsql, and your own code use to measure work.
- The Serilog logger, which already writes structured events to the sinks on the [Sinks](/building-a-saas/logging/sinks) page.

When the listener is active, completed activities become Serilog `LogEvent`s with a start time, duration, parent, kind, status, tags, and exception. Most sinks can store them as ordinary events; Seq, OpenTelemetry, and Zipkin understand the span fields and show the hierarchy. You can also start a span directly through a logger with `StartActivity()`.

SerilogTracing maps span concepts onto the event shape Serilog already has:

| Span feature | `LogEvent` property |
| --- | --- |
| Trace id | `TraceId` (`@tr` in expressions) |
| Span id | `SpanId` (`@sp` in expressions) |
| Parent id | `Properties["ParentSpanId"]` |
| Kind | `Properties["SpanKind"]` |
| Links | `Properties["SpanLinks"]` |
| Name | `MessageTemplate` |
| Start | `Properties["SpanStartTimestamp"]` |
| End | `Timestamp` |
| Status | `Level` |
| Status description or error event | `Exception` |
| Tags | `Properties[*]` |

## Packages

| Package | Version in these samples | Role |
| --- | --- | --- |
| SerilogTracing | 2.5.1 | Listener, `StartActivity()`, and activity-to-event conversion |
| SerilogTracing.Expressions | 2.5.1 | Console formatter, `TracingNameResolver`, `Elapsed()`, and `IsSpan()` |
| SerilogTracing.Instrumentation.AspNetCore | 2.5.1 | Route-aware ASP.NET Core request spans and incoming `traceparent` handling |
| SerilogTracing.Instrumentation.SqlClient | 2.5.1 | Command spans for `Microsoft.Data.SqlClient`; brings `Microsoft.Data.SqlClient` 7.1.1 |
| SerilogTracing.Sinks.Zipkin | 2.5.1 | Optional Zipkin export |
| Microsoft.EntityFrameworkCore.Sqlite | 11.0.1 | Provider for the runnable EF Core example; not a tracing package |

SerilogTracing 2.5.1 depends on Serilog 4.4.0 and works with the Serilog.AspNetCore 11.0.1 pipeline on the [overview](/building-a-saas/logging/overview) page. Npgsql emits activities through its `Npgsql` `ActivitySource` without an extra package.

## Setup

Create the logger normally, then create the listener once and keep it alive for the life of the process:

```csharp
using Serilog;
using Serilog.Templates.Themes;
using SerilogTracing;
using SerilogTracing.Expressions;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(Formatters.CreateConsoleTextFormatter(TemplateTheme.Code))
    .CreateLogger();

using var listener = new ActivityListenerConfiguration()
    .TraceToSharedLogger();
```

Three details matter:

- `TraceToSharedLogger()` resolves `Log.Logger` each time an activity completes. It keeps working after `AddSerilog` replaces the bootstrap logger with the final pipeline. `TraceTo(logger)` binds to one specific logger instance instead. Do not pass a snapshot of `Log.Logger` unless you mean it.
- The listener stays alive until it is disposed. Declare it once at the top of the application, outside the host lifecycle, or dispose it after the host stops. Disposing it stops tracing and detaches from the diagnostic listeners.
- `Formatters.CreateConsoleTextFormatter()` comes from SerilogTracing.Expressions. It prints a tree and the span duration, and it omits `SourceContext`. The [formatting section](#formatting) keeps the class name on lines that are not spans. A plain text template can show `TraceId`/`SpanId` too; an `ExpressionTemplate` uses `@tr` and `@sp`.

## A runnable tracing sample

This sample creates a root span with `StartActivity`, a child span from a custom `ActivitySource`, an inner logger span, and a log line inside the child. It uses a collecting sink to check that the parent links and the trace id are correct.

Save it as `tracing-basics.cs` and run `dotnet run tracing-basics.cs`.

```csharp
#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Sinks.Console@6.1.2
#:package SerilogTracing@2.5.1
#:package SerilogTracing.Expressions@2.5.1

using System.Diagnostics;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SerilogTracing;
using SerilogTracing.Expressions;

// SerilogTracing setup, a manual span, a custom ActivitySource child span, and a check of the trace.
// Save as tracing-basics.cs and run: dotnet run tracing-basics.cs

var events = new List<LogEvent>();

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(Formatters.CreateConsoleTextFormatter())
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

using var listener = new ActivityListenerConfiguration()
    .TraceToSharedLogger();

using (var checkout = Log.Logger.StartActivity("Checkout {OrderId}", "ord_42"))
{
    checkout.AddProperty("TenantId", "ten_acme");

    using (var price = BillingTelemetry.ActivitySource.StartActivity("Price order"))
    {
        price?.SetTag("OrderId", "ord_42");
        Log.Information("Priced order {OrderId}", "ord_42");

        using (var audit = Log.Logger.StartActivity("Write audit {AuditId}", "audit_1"))
        {
            audit.Complete();
        }
    }

    checkout.Complete();
}

await Log.CloseAndFlushAsync();

var spans = events.Where(IsSpan).ToArray();
var checkoutSpan = spans.Single(e => e.MessageTemplate.Text == "Checkout {OrderId}");
var priceSpan = spans.Single(e => e.MessageTemplate.Text == "Price order");
var auditSpan = spans.Single(e => e.MessageTemplate.Text == "Write audit {AuditId}");
var pricedLog = events.Single(e => !IsSpan(e) && e.MessageTemplate.Text == "Priced order {OrderId}");

if (checkoutSpan.Properties.ContainsKey("ParentSpanId"))
    throw new InvalidOperationException("The checkout span should be the root span.");

if (priceSpan.Properties["ParentSpanId"].ToString() != checkoutSpan.SpanId.ToString())
    throw new InvalidOperationException("The price span is not a child of the checkout span.");

if (auditSpan.Properties["ParentSpanId"].ToString() != priceSpan.SpanId.ToString())
    throw new InvalidOperationException("The audit span is not a child of the price span.");

if (pricedLog.TraceId != checkoutSpan.TraceId || pricedLog.SpanId != priceSpan.SpanId)
    throw new InvalidOperationException("The log inside the price span did not carry its trace and span id.");

if (Scalar(checkoutSpan, "TenantId") != "ten_acme" || Scalar(priceSpan, "OrderId") != "ord_42")
    throw new InvalidOperationException("Span properties did not reach the collecting sink.");

Console.WriteLine($"basics sample passed with {spans.Length} spans on trace {checkoutSpan.TraceId}");

static bool IsSpan(LogEvent logEvent) =>
    logEvent.Properties.ContainsKey("SpanStartTimestamp");

static string Scalar(LogEvent logEvent, string name) =>
    logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } scalar }
        ? scalar.ToString() ?? ""
        : "";

static class BillingTelemetry
{
    public static ActivitySource ActivitySource { get; } = new("Billing.Custom");
}

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}
```

```text
[..] │ Priced order ord_42
[..] ├ Write audit audit_1 (0.232 ms)
[..] ├ Price order (12.627 ms)
[..] └─ Checkout ord_42 (15.483 ms)
basics sample passed with 3 spans on trace f2edf6c6af92d96c6ee4754fad611658
```

`StartActivity` accepts a message template and returns a `LoggerActivity`. Use `AddProperty` for extra tags. Call `Complete()` explicitly when the span must end before shutdown, or call `Complete(LogEventLevel.Error, exception)` to mark a failed operation. Disposing the activity completes it if you have not called `Complete()` already. A span from an `ActivitySource` is picked up by the same listener; its display name and tags become the message template and properties.

## ASP.NET Core request spans

Add `Instrument.AspNetCoreRequests()` to the listener. It replaces the generic `Microsoft.AspNetCore.Hosting.HttpRequestIn` activity with a span from `SerilogTracing.Instrumentation.AspNetCore`, named `HTTP {RequestMethod} {RequestPath}`, with `RequestMethod` and `RequestPath` at the start and `StatusCode` at the end.

Use this instead of `UseSerilogRequestLogging` when SerilogTracing is installed. Both write a completion event for every request; registering both produces two lines per request. The request span is the single completion line in the [combined sample](/building-a-saas/logging/everything).

The options that matter:

- `MessageTemplate` changes the span name. `{StatusCode}` is added when the response finishes, so it can appear in the template.
- `IncomingTraceParent` controls the incoming `traceparent` header. `Accept` is the default: continue the caller's trace and span ids but ignore their sampling decision. `Ignore` starts a new trace, which is the right choice for public endpoints. `Trust` respects the caller's sampling decision too, for internal services.
- `PostSamplingFilter` suppresses an entire request span before it starts. Use it for health probes, the favicon, static files, and internal loopback calls. A span per stylesheet buries the request you are reading.
- `GetRequestProperties`, `GetResponseProperties`, and `IsErrorResponse` replace the defaults. If you supply your own request or response callback, keep the properties from the default (`RequestMethod`, `RequestPath`, `StatusCode`) yourself. `GetRequestProperties` runs when the span starts, before authentication and forwarded headers. Put `UserId` and the client IP in `GetResponseProperties`. Until forwarded headers have accepted `X-Forwarded-For`, the socket address is the client IP.
- A response of 500 or higher marks the span as Error. A 4xx response does not become a Warning automatically; log a separate Warning if your API policy needs that grading.

Tenant and user values set with `LogContext.PushProperty` are popped when middleware returns, before the request span is written. Set them as tags on `Activity.Current` as well. The tag stays on the request span after the scope ends. Application log lines inside the request still get the `LogContext` properties.

## The line that says only POST

`MinimumLevel.Override("Microsoft", LogEventLevel.Warning)` keeps the framework quiet. It also changes how the listener samples `Microsoft.AspNetCore`.

Before your sampling delegate runs, the listener asks the logger whether the activity's initial level is enabled. The default initial level is Information. Under that override, `IsEnabled(Information)` is false for `Microsoft.AspNetCore`, so the listener returns `ActivitySamplingResult.None` and `CreateActivity` returns null.

ASP.NET still times the request. When `CreateActivity` returns null it builds `new Activity()` on the empty default source. The display name of that activity is the HTTP method alone (`POST`, `GET`) until a route is matched. Serilog can write it as a span whose message is `POST`, with no path and an empty source. The request span from `SerilogTracing.Instrumentation.AspNetCore` is a different event, so a check that only counts that source still passes.

Set the listener's initial level for that source to the level the logger already allows:

```csharp
using var listener = new ActivityListenerConfiguration()
    .InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Instrument.AspNetCoreRequests()
    .TraceToSharedLogger();
```

`IsEnabled(Warning)` is then true, the hosting activity is created on `Microsoft.AspNetCore`, and the ASP.NET instrumentor replaces it with the request span. An initial level of Information or Debug fails the same check wherever the logger override is Warning. `InitialLevel.IgnoreChanges()` caches the level decision for the life of the listener, which is the wrong fix when `AddSerilog` replaces a reloadable bootstrap logger.

A custom `Sample.Using` has the same trap. Returning `ActivitySamplingResult.None` for `Microsoft.AspNetCore` makes `CreateActivity` return null again. Return `ActivitySamplingResult.PropagationData` for every source you are not recording. The hosting activity stays on `Microsoft.AspNetCore`, unrecorded, and Serilog does not write it. Pass `ignoreParent: true` when a recorded request must not pull in `HttpClient` or Npgsql activities you have left off. The combined sample records those activities on purpose and keeps the default sampler.

If a method-only span is still recorded, drop it. The request span carries `RequestPath` and the source `SerilogTracing.Instrumentation.AspNetCore`. A span from `Npgsql` or `System.Net.Http` has neither an empty source nor a message that is only the HTTP method, so this filter leaves those spans in place:

```csharp
loggerConfiguration.Filter.ByExcluding(logEvent =>
{
    if (!logEvent.Properties.ContainsKey("SpanStartTimestamp") ||
        logEvent.Properties.ContainsKey("RequestPath"))
        return false;

    if (!logEvent.Properties.TryGetValue("SourceContext", out var source))
    {
        return logEvent.MessageTemplate.Text is "GET" or "POST" or "PUT" or "PATCH"
            or "DELETE" or "HEAD" or "OPTIONS";
    }

    return source is ScalarValue { Value: string name }
        && (name.Length == 0 || name == "Microsoft.AspNetCore");
});
```

Save the sample as `tracing-aspnet.cs` and run `dotnet run tracing-aspnet.cs`. It sends a request with a fixed `traceparent`, checks that the server span continues that trace and uses the caller's span as its parent, checks that a manual child span joins the same trace, checks that `/health` produces no request span, checks that a 500 response is an Error span, and checks that no span is logged as only the HTTP method.

```csharp
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package SerilogTracing@2.5.1
#:package SerilogTracing.Instrumentation.AspNetCore@2.5.1
#:package SerilogTracing.Expressions@2.5.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Templates;
using Serilog.Templates.Themes;
using SerilogTracing;
using SerilogTracing.Expressions;

// ASP.NET Core request spans, IncomingTraceParent, a custom child span, health filtering,
// and a check that no span is logged as only the HTTP method.
// Save as tracing-aspnet.cs and run: dotnet run tracing-aspnet.cs

var events = new List<LogEvent>();
var formatter = new ExpressionTemplate(
    "[{@t:HH:mm:ss} {@l:u3}] trace={@tr} span={@sp} " +
    "{#if IsRootSpan()}└─ {#else if IsSpan()}├─ {#else if @sp is not null}│ {#else}◇ {#end}" +
    "{@m}{#if IsSpan()} ({Milliseconds(Elapsed()):0.###} ms){#end}\n{@x}",
    theme: TemplateTheme.Code,
    nameResolver: new TracingNameResolver());

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatter)
    .CreateBootstrapLogger();

using var listener = new ActivityListenerConfiguration()
    // The Microsoft override is Warning. An Information initial level makes the
    // listener return None, and ASP.NET then logs an activity named only "GET".
    .InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Instrument.AspNetCoreRequests(options =>
    {
        options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode}";
        options.IncomingTraceParent = IncomingTraceParent.Accept;
        options.PostSamplingFilter = context => !context.Request.Path.StartsWithSegments("/health");
    })
    .TraceToSharedLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .MinimumLevel.Override("Experimental.System.Net", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console(formatter)
        .WriteTo.Sink(new CollectingSink(events)));

    var app = builder.Build();
    app.Use(async (context, next) =>
    {
        const string tenantId = "ten_acme";
        context.Items["TenantId"] = tenantId;
        Activity.Current?.SetTag("TenantId", tenantId);
        await next();
    });

    app.MapGet("/invoices/{invoiceId}", (string invoiceId) =>
    {
        using var activity = Log.Logger.StartActivity("Load invoice {InvoiceId}", invoiceId);
        Log.Information("Loaded invoice {InvoiceId}", invoiceId);
        return Results.Ok(new InvoiceBody(invoiceId));
    });
    app.MapGet("/boom", () => Results.StatusCode(500));
    app.MapGet("/health", () => Results.Ok(new HealthStatus("Healthy")));

    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var http = new HttpClient { BaseAddress = new Uri(address) };

    const string incomingTrace = "0af7651916cd43dd8448eb211c80319c";
    const string incomingSpan = "b7ad6b7169203331";
    using (var request = new HttpRequestMessage(HttpMethod.Get, "/invoices/inv_7"))
    {
        request.Headers.Add("traceparent", $"00-{incomingTrace}-{incomingSpan}-01");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    using (var response = await http.GetAsync("/boom"))
        if ((int)response.StatusCode != 500)
            throw new InvalidOperationException("The boom endpoint did not return 500.");

    using (var response = await http.GetAsync("/health"))
        response.EnsureSuccessStatusCode();

    await app.StopAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Billing API terminated during startup");
    Environment.ExitCode = 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

var serverSpans = events
    .Where(logEvent => IsSpan(logEvent) && Source(logEvent) == "SerilogTracing.Instrumentation.AspNetCore")
    .ToArray();
var requestSpan = serverSpans.Single(span => Scalar(span, "RequestPath") == "/invoices/inv_7");
var childSpan = events.Single(logEvent => IsSpan(logEvent) && logEvent.MessageTemplate.Text == "Load invoice {InvoiceId}");

if (requestSpan.TraceId?.ToString() != "0af7651916cd43dd8448eb211c80319c")
    throw new InvalidOperationException("The incoming traceparent trace id was not continued.");

if (Scalar(requestSpan, "ParentSpanId") != "b7ad6b7169203331")
    throw new InvalidOperationException("The incoming traceparent span id was not used as the parent.");

if (Scalar(requestSpan, "StatusCode") != "200" || Scalar(requestSpan, "TenantId") != "ten_acme")
    throw new InvalidOperationException("The request span is missing its status or tenant property.");

if (childSpan.TraceId != requestSpan.TraceId || Scalar(childSpan, "ParentSpanId") != requestSpan.SpanId.ToString())
    throw new InvalidOperationException("The manual child span did not join the request trace.");

if (serverSpans.Any(span => Scalar(span, "RequestPath") == "/health"))
    throw new InvalidOperationException("The health request produced a span.");

var boomSpan = serverSpans.Single(span => Scalar(span, "RequestPath") == "/boom");
if (boomSpan.Level != LogEventLevel.Error || Scalar(boomSpan, "StatusCode") != "500")
    throw new InvalidOperationException("The failed request was not recorded as an error span.");

if (events.Any(logEvent => IsSpan(logEvent) && logEvent.MessageTemplate.Text is "GET" or "POST" or "PUT"
        or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"))
    throw new InvalidOperationException("A hosting activity was logged with only the HTTP method.");

Console.WriteLine($"aspnet tracing sample passed with {serverSpans.Length} request spans");

static bool IsSpan(LogEvent logEvent) =>
    logEvent.Properties.ContainsKey("SpanStartTimestamp");

static string Scalar(LogEvent logEvent, string name) =>
    logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } scalar }
        ? scalar.ToString() ?? ""
        : "";

static string Source(LogEvent logEvent) => Scalar(logEvent, "SourceContext");

internal sealed record InvoiceBody(string InvoiceId);
internal sealed record HealthStatus(string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceBody))]
[JsonSerializable(typeof(HealthStatus))]
internal partial class BillingJsonContext : JsonSerializerContext;

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}
```

```text
[..] trace=0af7651916cd43dd8448eb211c80319c span=05b4743c0d7a2fbc │ Loaded invoice inv_7
[..] trace=0af7651916cd43dd8448eb211c80319c span=05b4743c0d7a2fbc ├─ Load invoice inv_7 (2.617 ms)
[..] trace=0af7651916cd43dd8448eb211c80319c span=0da27c8cda578ef4 ├─ HTTP GET /invoices/inv_7 responded 200 (20.119 ms)
[..] trace=80b83f8efbb2807b6e214e52bd66fa16 span=56a9184c7d720266 ├─ HTTP GET /boom responded 500 (0.542 ms)
aspnet tracing sample passed with 2 request spans
```

## HttpClient

`HttpClient` requests are instrumented by default. The default instrumentor is included when the listener is created; add `Instrument.HttpClientRequests(...)` only to change its template or callbacks. The `System.Net.Http` span is a child of the current request span, uses the message template `HTTP {RequestMethod} {RequestUri}`, includes `StatusCode`, and treats a response of 400 or higher as an Error. Query string, user name, password, and fragment are trimmed from `RequestUri` by default.

```csharp
using var listener = new ActivityListenerConfiguration()
    .Instrument.HttpClientRequests(options =>
    {
        options.MessageTemplate = "Call {RequestMethod} {RequestUri}";
        options.IsErrorResponse = response => (int)response.StatusCode >= 500;
    })
    .TraceToSharedLogger();
```

To replace the default instrumentor rather than add a second one, turn defaults off first:

```csharp
using var listener = new ActivityListenerConfiguration()
    .Instrument.WithDefaultInstrumentation(false)
    .Instrument.HttpClientRequests()
    .TraceToSharedLogger();
```

The `traceparent` header on a real socket is written by `SocketsHttpHandler` from `Activity.Current`, which is the `HttpClient` span. A fake `HttpMessageHandler` used as a test double never opens a socket, so it produces no `HttpClient` activity and does not propagate `traceparent`. That is why the combined sample posts to its own loopback endpoint at `/internal/receipts/{invoiceId}`; the receiving request span continues the same trace and the response returns the `traceparent` that was sent.

A broad `MinimumLevel.Override("System", LogEventLevel.Warning)` also suppresses `System.Net.Http` spans, because the activity source name is used as the logger's `SourceContext`. Add an explicit `System.Net.Http` override at Information and filter out its non-span framework lines, or use `InitialLevel.Override("System.Net.Http", LogEventLevel.Warning)` if a Warning-level span is acceptable. The combined sample uses the explicit override and keeps only events with `SpanStartTimestamp`.

## EF Core

EF Core writes command events to the `Microsoft.EntityFrameworkCore` `DiagnosticListener`; it does not publish an `ActivitySource` for its commands. SerilogTracing ships an instrumentor for ASP.NET Core requests and one for `Microsoft.Data.SqlClient`, but not one for EF Core. Add a small instrumentor using the same public extension points the SQL client package uses: `IActivityInstrumentor` and `IInstrumentationEventObserver`.

The instrumentor below subscribes to the EF Core command events (`CommandExecuting`, `CommandExecuted`, `CommandError`, and `CommandCanceled`), starts an `Activity` from the `Billing.EntityFrameworkCore` source, sets the message template `EF {Operation} {Database}`, and adds `Provider` and, after completion, `Result`. An error event marks the span as Error and attaches the exception. Command text and parameter values are not captured by default; a SQL statement or its parameters can contain customer data.

Register it with `.Instrument.With(new EfCoreCommandActivityInstrumentor())`. `With` adds an instrumentor without removing the default `HttpClient` instrumentor. The approach works with any EF Core provider; the runnable sample uses SQLite because it needs no database server.

```csharp
using var listener = new ActivityListenerConfiguration()
    .Instrument.With(new EfCoreCommandActivityInstrumentor())
    .TraceToSharedLogger();
```

Save the full sample as `tracing-efcore.cs` and run `dotnet run tracing-efcore.cs`. It creates a SQLite database, fetches one invoice inside a logger span, and checks that the EF Core command span is a child of that span with the right trace id, operation, database, and provider.

```csharp
#:property PublishAot=false
#:sdk Microsoft.NET.Sdk
#:package Serilog@4.4.2
#:package Serilog.Sinks.Console@6.1.2
#:package SerilogTracing@2.5.1
#:package SerilogTracing.Expressions@2.5.1
#:package Microsoft.EntityFrameworkCore.Sqlite@11.0.1

using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using SerilogTracing;
using SerilogTracing.Expressions;
using SerilogTracing.Instrumentation;

// EF Core command spans through the Microsoft.EntityFrameworkCore DiagnosticListener.
// Save as tracing-efcore.cs and run: dotnet run tracing-efcore.cs

var events = new List<LogEvent>();

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(Formatters.CreateConsoleTextFormatter())
    .WriteTo.Sink(new CollectingSink(events))
    .CreateLogger();

using var listener = new ActivityListenerConfiguration()
    .Instrument.With(new EfCoreCommandActivityInstrumentor())
    .TraceToSharedLogger();

var dbPath = Path.Combine(Path.GetTempPath(), "billing-tracing.db");
File.Delete(dbPath);
var options = new DbContextOptionsBuilder<BillingDb>()
    .UseSqlite($"Data Source={dbPath}")
    .Options;

await using (var setup = new BillingDb(options))
{
    await setup.Database.EnsureCreatedAsync();
    setup.Invoices.Add(new Invoice { Id = "inv_7", Amount = 19.00m });
    await setup.SaveChangesAsync();
}

events.Clear();

using (var fetch = Log.Logger.StartActivity("Fetch invoice {InvoiceId}", "inv_7"))
{
    await using var db = new BillingDb(options);
    var invoice = await db.Invoices.SingleAsync(item => item.Id == "inv_7");
    if (invoice.Amount != 19.00m)
        throw new InvalidOperationException("The seeded invoice was not loaded.");
    fetch.Complete();
}

await Log.CloseAndFlushAsync();

var rootSpan = events.Single(logEvent =>
    IsSpan(logEvent) && logEvent.MessageTemplate.Text == "Fetch invoice {InvoiceId}");
var efSpan = events.Single(logEvent =>
    IsSpan(logEvent) && logEvent.MessageTemplate.Text == "EF {Operation} {Database}");

if (efSpan.TraceId != rootSpan.TraceId || Scalar(efSpan, "ParentSpanId") != rootSpan.SpanId.ToString())
    throw new InvalidOperationException("The EF span is not a child of the fetch span.");

if (Scalar(efSpan, "Operation") != "SELECT" || Scalar(efSpan, "Database") != "main")
    throw new InvalidOperationException("The EF span is missing its operation or database property.");

if (!Scalar(efSpan, "Provider").Contains("Sqlite", StringComparison.Ordinal))
    throw new InvalidOperationException("The EF span is missing its provider property.");

Console.WriteLine($"ef core tracing sample passed with {events.Count} events");

static bool IsSpan(LogEvent logEvent) =>
    logEvent.Properties.ContainsKey("SpanStartTimestamp");

static string Scalar(LogEvent logEvent, string name) =>
    logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } scalar }
        ? scalar.ToString() ?? ""
        : "";

sealed class BillingDb(DbContextOptions<BillingDb> options) : DbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}

sealed class Invoice
{
    public string Id { get; set; } = "";
    public decimal Amount { get; set; }
}

sealed class CollectingSink(List<LogEvent> events) : ILogEventSink
{
    public void Emit(LogEvent logEvent) => events.Add(logEvent);
}

sealed class EfCoreCommandActivityInstrumentor : IActivityInstrumentor, IInstrumentationEventObserver
{
    const string DiagnosticListenerName = "Microsoft.EntityFrameworkCore";
    const string CommandExecuting = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    const string CommandExecuted = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    const string CommandError = "Microsoft.EntityFrameworkCore.Database.Command.CommandError";
    const string CommandCanceled = "Microsoft.EntityFrameworkCore.Database.Command.CommandCanceled";

    static readonly ActivitySource ActivitySource = new("Billing.EntityFrameworkCore");
    static readonly MessageTemplate MessageTemplate = new MessageTemplateParser().Parse("EF {Operation} {Database}");

    public bool ShouldSubscribeTo(string diagnosticListenerName) =>
        diagnosticListenerName == DiagnosticListenerName;

    public void InstrumentActivity(Activity activity, string eventName, object eventArgs)
    {
    }

    public void OnNext(string eventName, object? eventArgs)
    {
        switch (eventName)
        {
            case CommandExecuting:
            {
                var command = Get<DbCommand>(eventArgs, "Command");
                if (command is null)
                    return;

                var context = Get<DbContext>(eventArgs, "Context");
                var activity = ActivitySource.StartActivity("EF query", ActivityKind.Client);
                if (activity is null)
                    return;

                var database = command.Connection?.Database ?? "";
                var operation = OperationOf(command);
                ActivityInstrumentation.SetMessageTemplateOverride(activity, MessageTemplate);
                ActivityInstrumentation.SetLogEventProperties(
                    activity,
                    new LogEventProperty("Database", new ScalarValue(database)),
                    new LogEventProperty("Operation", new ScalarValue(operation)),
                    new LogEventProperty("Provider", new ScalarValue(context?.Database.ProviderName ?? command.GetType().FullName ?? "unknown")));
                activity.DisplayName = $"EF {operation} {database}";
                break;
            }
            case CommandExecuted:
            {
                var activity = Activity.Current;
                if (activity?.Source != ActivitySource)
                    return;

                if (Get<object>(eventArgs, "Result") is { } result)
                    ActivityInstrumentation.SetLogEventProperty(activity, "Result", new ScalarValue(result));

                activity.Stop();
                break;
            }
            case CommandError:
            {
                var activity = Activity.Current;
                if (activity?.Source != ActivitySource)
                    return;

                if (Get<Exception>(eventArgs, "Exception") is { } exception)
                {
                    ActivityInstrumentation.TrySetException(activity, exception);
                    activity.SetStatus(ActivityStatusCode.Error, exception.Message);
                }
                else
                {
                    activity.SetStatus(ActivityStatusCode.Error);
                }

                activity.Stop();
                break;
            }
            case CommandCanceled:
            {
                var activity = Activity.Current;
                if (activity?.Source != ActivitySource)
                    return;

                activity.SetStatus(ActivityStatusCode.Error);
                activity.Stop();
                break;
            }
        }
    }

    static T? Get<T>(object? payload, string name) where T : class
    {
        if (payload is null)
            return null;

        var property = payload.GetType().GetProperty(
            name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return property?.GetValue(payload) as T;
    }

    static string OperationOf(DbCommand command)
    {
        var text = command.CommandText.TrimStart();
        var end = text.IndexOfAny([' ', '\r', '\n', '\t']);
        var word = end < 0 ? text : text[..end];
        return word.ToUpperInvariant() switch
        {
            "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXEC" or "PRAGMA" or "CREATE" => word.ToUpperInvariant(),
            _ => command.CommandType.ToString().ToUpperInvariant()
        };
    }
}
```

```text
[..] └─ EF PRAGMA main (5.801 ms)
[..] └─ EF CREATE main (0.603 ms)
[..] └─ EF INSERT main (2.013 ms)
[..] ├ EF SELECT main (0.077 ms)
[..] └─ Fetch invoice inv_7 (108.023 ms)
ef core tracing sample passed with 2 events
```

If your application already uses the OpenTelemetry SDK, the pre-release `OpenTelemetry.Instrumentation.EntityFrameworkCore` package can also bridge these diagnostic events to an `ActivitySource`; SerilogTracing's listener can consume those activities too. The instrumentor above avoids adding the OpenTelemetry SDK when SerilogTracing is the only tracing pipeline.

## SQL Server and Npgsql

`Microsoft.Data.SqlClient` does not create spans by default. Add the SerilogTracing SQL client instrumentation package and register it:

```csharp
using var listener = new ActivityListenerConfiguration()
    .Instrument.SqlClientCommands(options =>
    {
        options.MessageTemplate = "SQL {Operation} {Database}";
        options.IncludeCommandText = false;
        options.InferOperation = true;
    })
    .TraceToSharedLogger();
```

The default template is `SQL {Operation} {Database}`. The default properties are `Operation`, `Database`, and `NetworkServerTime` after the command finishes. `IncludeCommandText` stays false because command text can contain sensitive values; `InferOperation` attempts a simple `SELECT`, `INSERT`, `UPDATE`, `DELETE`, or `EXEC` classification from the text. `GetCommandProperties` and `GetStatisticsProperties` replace the default callbacks if you need a custom shape.

Npgsql already emits activities for commands from its `Npgsql` `ActivitySource`; no extra package is required. The source inherits the same level rules as every other logger:

```csharp
using var listener = new ActivityListenerConfiguration()
    .InitialLevel.Override("Npgsql", LogEventLevel.Debug)
    .TraceToSharedLogger();
```

`InitialLevel.Override` sets the level assigned when an activity starts, but the logger still performs its normal level check. With the default Information minimum level, assigning `Debug` suppresses Npgsql spans; turn Debug on for that source only while you are diagnosing a query. Setting `Warning` raises the initial level instead and keeps the span at Warning.

If you use EF Core with Npgsql and also register the EF Core instrumentor above, both an EF command span and an Npgsql command span are produced for one query. Keep one, or lower the source you do not want with `InitialLevel.Override("Npgsql", LogEventLevel.Debug)` when the logger minimum level is Information. Libraries that publish an `ActivitySource` (Npgsql, `System.Net.Http`, ASP.NET Core, and others) appear automatically once the listener is active; a library that only writes a `DiagnosticListener` needs an instrumentor like the SQL client and EF Core examples.

## Custom spans and background work

Use `StartActivity` when the work is yours and you want the span written through a particular logger:

```csharp
var context = ActivityContext.Parse(traceparent, null);

using var activity = Log.Logger.StartActivity(
    ActivityKind.Server,
    context,
    LogEventLevel.Information,
    "Handle payment for {InvoiceId}",
    invoiceId);
activity.AddProperty("TenantId", tenantId);

// Log lines here carry the same trace id and span id.
activity.Complete();
```

Use `new ActivitySource("Billing.Payments")` when you want the span to be visible to other `System.Diagnostics` listeners as well as SerilogTracing. The listener picks up every source, and `SetTag` on the activity becomes a property on the event. Put quiet sources under `InitialLevel.Override`.

A background job has no ambient request. Carry the trace id and parent span id on the job message, rebuild an `ActivityContext` with `isRemote: true`, and call `Log.Logger.StartActivity(ActivityKind.Consumer, parentContext, ...)` so the worker's span continues the request trace. The [background work](/building-a-saas/logging/background-work) page shows the complete worker sample with SerilogTracing.

## Formatting

For console output, `Formatters.CreateConsoleTextFormatter()` gives spans a tree and a duration. It does not print `SourceContext`, so a line from `Billing.Invoices` loses the class name. For a custom template, use `SerilogTracing.Expressions` with `TracingNameResolver`. It adds `IsSpan()`, `IsRootSpan()`, `Elapsed()`, `Milliseconds()`, `Microseconds()`, and `Nanoseconds()` to Serilog expressions. Keep the last segment of `SourceContext` on lines that are not spans. The glyphs match the stock formatter: `└─` for the root span, `├` for a child span, `│` for a log inside a span, and `┆` for a log outside one.

```csharp
const string shortSource =
    "Coalesce(Substring(SourceContext, LastIndexOf(SourceContext, '.') + 1), SourceContext)";

var formatter = new ExpressionTemplate(
    "[{@t:HH:mm:ss} {@l:u3}] " +
    "{#if IsRootSpan()}└─ {#else if IsSpan()}├ {#else if @sp is not null}│ {#else}┆ {#end}" +
    "{#if not IsSpan() and " + shortSource + " is not null}{" + shortSource + "} {#end}" +
    "{@m}{#if IsSpan()} ({Milliseconds(Elapsed()):0.###} ms){#end}\n{@x}",
    theme: TemplateTheme.Code,
    nameResolver: new TracingNameResolver());
```

`WithSpanTimingMilliseconds()` (from SerilogTracing) adds an `Elapsed` property to every span event, which is useful for a text template or compact JSON that cannot call the expression functions. Compact JSON already writes `TraceId`, `SpanId`, and the span properties (`SpanStartTimestamp`, `ParentSpanId`, `SpanKind`) as regular event fields.

## Sinks, levels, and sampling

The sinks on the [Sinks](/building-a-saas/logging/sinks) page accept spans without any tracing-specific change. Seq shows the span hierarchy. `WriteTo.OpenTelemetry()` recognises events carrying `SpanStartTimestamp` and sends them as OTLP traces while ordinary events go as OTLP logs; leave `Endpoint` as the collector base address and it appends `/v1/logs` and `/v1/traces`. Zipkin is available through `SerilogTracing.Sinks.Zipkin`. Console, file, and other flat sinks still receive the span events with their timing properties.

Levels and sampling answer different questions:

- `MinimumLevel.Override("Some.Source", LogEventLevel.Warning)` drops spans from that activity source. A broad `Microsoft` or `System` override also drops the spans under those prefixes, including `System.Net.Http` and EF Core's own logs. Add a more specific override for the span source when you want the span but not the framework's ordinary log lines.
- `InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)` is required when the logger override for `Microsoft` is Warning. The listener calls `IsEnabled` with the initial level before sampling. The default initial level is Information, that check fails, and the listener returns `None`. ASP.NET then builds an activity named only with the HTTP method. An initial level of Information or Debug fails the same check. See [The line that says only POST](#the-line-that-says-only-post).
- `InitialLevel.Override("Npgsql", LogEventLevel.Debug)` sets the level assigned to a source's activities when they start; the logger's minimum level is still checked. With the default Information minimum, `Debug` lowers the source out of the pipeline, while `Warning` raises its spans to Warning. `InitialLevel.IgnoreChanges()` caches the level decision for the listener's lifetime as a performance optimisation; leave it off when the logger levels can be reloaded at runtime.
- `Sample.AllTraces()` is the default. `Sample.OneTraceIn(1000)` records one root trace in a thousand. `Sample.Using(...)` plugs in a custom policy. Returning `None` for `Microsoft.AspNetCore` causes the method-only activity above; return `PropagationData` for sources you are not recording, and pass `ignoreParent: true` when a recorded request must not pull those sources in. `PostSamplingFilter` on the ASP.NET Core instrumentor suppresses specific requests before sampling. `IncomingTraceParent` decides whether a caller's sampling decision is trusted.
- Sampling affects spans only. Log events written during an unsampled trace are still recorded and still carry the trace and span ids; the matching spans are simply absent. Trace sampling and log leveling are separate controls.

```csharp
using var listener = new ActivityListenerConfiguration()
    .Sample.OneTraceIn(1000)
    .InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .InitialLevel.Override("Npgsql", LogEventLevel.Debug)
    .Instrument.AspNetCoreRequests(options =>
        options.IncomingTraceParent = IncomingTraceParent.Trust)
    .TraceToSharedLogger();
```

Use `ActivityEvents.AsLogEvents()` on the listener configuration if you also want embedded `ActivityEvent` objects written as separate log events. Exception events already map to the span's `Exception` and are not duplicated.

## Testing spans

The collecting sink used throughout this section is enough to test tracing. Spans are the events whose `Properties` contain `SpanStartTimestamp`. The trace and span ids are the event's `TraceId` and `SpanId`; the parent id is `Properties["ParentSpanId"]`. `tracing-basics.cs` proves the parent chain for a manual span, a custom `ActivitySource` span, and a nested logger span. `tracing-aspnet.cs` proves `IncomingTraceParent`, the health filter, error status, tenant tags, and that no span is logged as only the HTTP method. Use the same checks in application tests rather than asserting only that a message was written.

## Fully integrated example

The [combined sample](/building-a-saas/logging/everything) puts the whole pipeline in one file: bootstrap logger, levels, enrichers, ASP.NET Core request spans, `HttpClient` spans with `traceparent` propagation, EF Core command spans, SQL Server instrumentation registration, a custom `ActivitySource`, a background worker continuing the request trace, tenant and correlation tags, redaction, and exception handling.

## Related Topics

- See [Correlation](/building-a-saas/logging/correlation)
- See [Background work and cost](/building-a-saas/logging/background-work)
- See [Sinks](/building-a-saas/logging/sinks)
- See [Combined sample](/building-a-saas/logging/everything)
- See [SerilogTracing README](https://github.com/serilog-tracing/serilog-tracing)
