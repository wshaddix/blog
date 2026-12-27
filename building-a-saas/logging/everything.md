---
title: Combined sample
order: 20
---

# Combined sample

The billing API's logging and tracing pipeline in one file, from the bootstrap logger through the worker that continues the request's trace with a SerilogTracing span.

## What one request shows

`POST /invoices/{invoiceId}/pay` with a tenant, a user, and a correlation id writes the payment inside a request span, starts a `Pay invoice` span, and hands the span id to the worker. The worker starts a consumer span with the same trace id. The response body repeats both trace ids so you can see they match.

`GET /invoices/{invoiceId}` queries SQLite through EF Core inside a custom `ActivitySource` span and returns the invoice. `GET /receipts/{invoiceId}` posts to the app's own `/internal/receipts/{invoiceId}` endpoint over a real loopback socket; the response carries the `traceparent`, `X-Trace-Id`, and `X-Correlation-ID` the client sent, so the outbound `HttpClient` span and the receiving request span share the same trace. `POST /accounts/reset` stores the signup with the password masked. `GET /invoices/boom` returns a problem document and one error log. `GET /health` returns 200 and produces no request span.

Save the sample as `logging-everything.cs` and run `dotnet run logging-everything.cs`. It listens on `http://127.0.0.1:5180` so the `receipts` client can call its own internal endpoint.

## Tracing sources in this sample

| Source | How it gets into the trace |
| --- | --- |
| ASP.NET Core request | `Instrument.AspNetCoreRequests()` replaces the generic request activity with `HTTP {RequestMethod} {RequestPath} responded {StatusCode}`. `InitialLevel.Override("Microsoft.AspNetCore", Warning)` keeps the `Microsoft` Warning override from replacing that span with a line that says only `POST` |
| `HttpClient` | The default SerilogTracing instrumentor adds the `System.Net.Http` span and `SocketsHttpHandler` propagates `traceparent` to the loopback call |
| EF Core | `EfCoreCommandActivityInstrumentor` bridges the `Microsoft.EntityFrameworkCore` diagnostic events into `EF {Operation} {Database}` spans |
| SQL Server | `Instrument.SqlClientCommands()` is registered for `Microsoft.Data.SqlClient` commands; SQLite is used in the runnable sample so no SQL Server is required |
| Custom `ActivitySource` | `BillingTelemetry.ActivitySource` creates `Pay invoice` and `Load invoice` spans |
| Manual span and worker | `Log.Logger.StartActivity()` writes the `Send invoice` consumer span under the request span's `ActivityContext` |

The SQL Server registration is harmless without a SQL Server command; in an application whose provider is SQL Server it starts producing command spans as soon as `Microsoft.Data.SqlClient` executes one. The EF Core instrumentor is in the file so the sample runs with SQLite; keep it as-is for another provider.

## The code

```csharp
#:property PublishAot=false
#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package SerilogTracing@2.5.1
#:package SerilogTracing.Instrumentation.AspNetCore@2.5.1
#:package SerilogTracing.Instrumentation.SqlClient@2.5.1
#:package SerilogTracing.Expressions@2.5.1
#:package Serilog.Enrichers.Environment@3.0.1
#:package Serilog.Enrichers.Process@3.0.0
#:package Serilog.Expressions@5.1.1
#:package Microsoft.EntityFrameworkCore.Sqlite@11.0.1
#:package Microsoft.Extensions.Compliance.Redaction@11.1.0
#:package Microsoft.Extensions.Telemetry@11.1.0
#:package System.Text.Json@11.0.1

using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Serilog;
using Serilog.Context;
using Serilog.Events;
using Serilog.Parsing;
using Serilog.Templates;
using Serilog.Templates.Themes;
using SerilogTracing;
using SerilogTracing.Expressions;
using SerilogTracing.Instrumentation;

// The billing API's logging and tracing pipeline in one file: bootstrap, levels, enrichers,
// SerilogTracing for ASP.NET Core requests, HttpClient, EF Core, SQL Server, custom spans,
// tenant and correlation properties, a worker, redaction, and problem details.
// Save as logging-everything.cs and run: dotnet run logging-everything.cs

AppContext.SetSwitch("Serilog.Capturing.IsStructureValueSupported", true);

var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0";
var formatter = new ExpressionTemplate(
    "[{@t:HH:mm:ss} {@l:u3}] trace={@tr} span={@sp} " +
    "{#if IsRootSpan()}└─ {#else if IsSpan()}├─ {#else if @sp is not null}│ {#else}◇ {#end}" +
    "{@m}{#if IsSpan()} ({Milliseconds(Elapsed()):0.###} ms){#end}
{@x}",
    theme: TemplateTheme.Code,
    nameResolver: new TracingNameResolver());

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console(formatter)
    .CreateBootstrapLogger();

using var listener = new ActivityListenerConfiguration()
    // The Microsoft override is Warning. An Information initial level makes the
    // listener return None, and ASP.NET then logs an activity named only "POST".
    .InitialLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Instrument.AspNetCoreRequests(options =>
    {
        options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode}";
        options.IncomingTraceParent = IncomingTraceParent.Accept;
        options.PostSamplingFilter = context => !context.Request.Path.StartsWithSegments("/health");
    })
    .Instrument.With(new EfCoreCommandActivityInstrumentor())
    .Instrument.SqlClientCommands()
    .TraceToSharedLogger();

try
{
    Log.Information("Bootstrap logger is ready");

    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.UseUrls("http://127.0.0.1:5180");
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Logging.ClearProviders();
    builder.Services.AddRedaction(redaction =>
        redaction.SetRedactor<MaskRedactor>(DataTaxonomy.Secret));
    builder.Logging.EnableRedaction();
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http", LogEventLevel.Information)
        .MinimumLevel.Override("Experimental.System.Net", LogEventLevel.Warning)
        .Filter.ByExcluding(logEvent =>
            logEvent.Properties.TryGetValue("SourceContext", out var source) &&
            source.ToString().Contains("System.Net.Http", StringComparison.Ordinal) &&
            !logEvent.Properties.ContainsKey("SpanStartTimestamp"))
        .Filter.ByExcluding("RequestPath like '/health%'")
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithEnvironmentName()
        .Enrich.WithProcessId()
        .Enrich.WithProperty("Application", "Billing")
        .Enrich.WithProperty("Version", version)
        .Destructure.ByTransforming<Signup>(signup => new { signup.Email, Password = "****" })
        .WriteTo.Console(formatter));

    var dbPath = Path.Combine(Path.GetTempPath(), "billing-everything.db");
    File.Delete(dbPath);
    builder.Services.AddDbContext<BillingDb>(options => options.UseSqlite($"Data Source={dbPath}"));
    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions["traceId"] =
                Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        };
    });
    builder.Services.AddExceptionHandler<BillingExceptionHandler>();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<InvoiceQueue>();
    builder.Services.AddHostedService<InvoiceWorker>();
    builder.Services.AddTransient<OutboundCorrelationHandler>();
    builder.Services.AddHttpClient("receipts", client => client.BaseAddress = new Uri("http://127.0.0.1:5180"))
        .AddHttpMessageHandler<OutboundCorrelationHandler>();

    var app = builder.Build();

    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<BillingDb>();
        await db.Database.EnsureCreatedAsync();
        db.Invoices.AddRange(
            new Invoice { Id = "inv_5", Amount = 42.50m },
            new Invoice { Id = "inv_7", Amount = 19.00m });
        await db.SaveChangesAsync();
    }

    app.Use(CorrelationMiddleware);
    app.UseExceptionHandler();
    app.Use(TenantMiddleware);

    app.MapGet("/health", () => Results.Ok(new HealthStatus("Healthy")));

    app.MapPost("/internal/receipts/{invoiceId}", (string invoiceId, HttpContext httpContext) =>
        Results.Ok(new OutboundCall(
            invoiceId,
            httpContext.Request.Headers["traceparent"].ToString(),
            httpContext.Request.Headers["X-Trace-Id"].ToString(),
            httpContext.Request.Headers["X-Correlation-ID"].ToString())));

    app.MapPost("/invoices/{invoiceId}/pay", async (
        string invoiceId,
        HttpContext httpContext,
        InvoiceQueue queue,
        ILoggerFactory loggerFactory) =>
    {
        using var activity = BillingTelemetry.ActivitySource.StartActivity("Pay invoice");
        activity?.SetTag("InvoiceId", invoiceId);
        activity?.SetTag("TenantId", httpContext.Items["TenantId"]);

        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Marked invoice {InvoiceId} paid", invoiceId);

        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        var spanId = Activity.Current?.SpanId.ToString() ?? ActivitySpanId.CreateRandom().ToString();
        var correlationId = httpContext.Items["CorrelationId"] as string ?? traceId;
        var tenantId = (string)httpContext.Items["TenantId"]!;
        var userId = (string)httpContext.Items["UserId"]!;

        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.Writer.WriteAsync(new InvoiceJob(invoiceId, tenantId, userId, traceId, spanId, correlationId, completed));
        var workerTrace = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        return Results.Ok(new PaymentResult(invoiceId, tenantId, userId, traceId, workerTrace));
    });

    app.MapPost("/accounts/reset", (Signup signup, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Accounts");
        logger.LogInformation("Signup {@Signup}", signup);
        BillingLog.ResetRequested(logger, signup.Password);
        return Results.Accepted();
    });

    app.MapGet("/receipts/{invoiceId}", async (string invoiceId, IHttpClientFactory httpClientFactory, IHttpContextAccessor accessor) =>
    {
        var client = httpClientFactory.CreateClient("receipts");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/receipts/{invoiceId}");
        if (accessor.HttpContext?.Items["CorrelationId"] is string correlationId)
            request.Options.Set(OutboundCorrelationHandler.CorrelationIdOption, correlationId);

        using var response = await client.SendAsync(request);
        var call = await response.Content.ReadFromJsonAsync(BillingJsonContext.Default.OutboundCall);
        return Results.Ok(call);
    });

    app.MapGet("/invoices/{invoiceId}", async (string invoiceId, BillingDb db) =>
    {
        if (invoiceId == "boom")
            throw new InvalidOperationException("The payment provider timed out.");

        using var activity = BillingTelemetry.ActivitySource.StartActivity("Load invoice");
        activity?.SetTag("InvoiceId", invoiceId);

        var invoice = await db.Invoices.SingleOrDefaultAsync(item => item.Id == invoiceId);
        return Results.Ok(new InvoiceBody(invoiceId, invoice?.Amount ?? 0));
    });

    await app.RunAsync();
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

static async Task CorrelationMiddleware(HttpContext context, RequestDelegate next)
{
    const string headerName = "X-Correlation-ID";
    var incoming = context.Request.Headers[headerName].ToString();
    var correlationId = IsSafeToken(incoming) ? incoming : null;
    var activity = Activity.Current;
    var traceId = activity?.TraceId.ToString() ?? context.TraceIdentifier;

    context.Items["TraceId"] = traceId;
    context.Items["CorrelationId"] = correlationId;
    context.Response.Headers["X-Trace-Id"] = traceId;
    if (correlationId is not null)
    {
        context.Response.Headers[headerName] = correlationId;
        activity?.SetTag("CorrelationId", correlationId);
    }

    using (correlationId is null ? null : LogContext.PushProperty("CorrelationId", correlationId))
    {
        await next(context);
    }
}

static async Task TenantMiddleware(HttpContext context, RequestDelegate next)
{
    if (context.Request.Path.StartsWithSegments("/health") ||
        context.Request.Path.StartsWithSegments("/internal"))
    {
        await next(context);
        return;
    }

    var tenantId = context.Request.Headers["X-Tenant-Id"].ToString();
    var userId = context.Request.Headers["X-User-Id"].ToString();
    if (!IsSafeToken(tenantId) || !IsSafeToken(userId))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("Tenant id and user id must be short tokens.");
        return;
    }

    context.Items["TenantId"] = tenantId;
    context.Items["UserId"] = userId;
    Activity.Current?.SetTag("TenantId", tenantId);
    Activity.Current?.SetTag("UserId", userId);
    using (LogContext.PushProperty("TenantId", tenantId))
    using (LogContext.PushProperty("UserId", userId))
    {
        await next(context);
    }
}

static bool IsSafeToken(string? value)
{
    if (string.IsNullOrEmpty(value) || value.Length > 64)
        return false;

    foreach (var character in value)
    {
        if (character is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.'))
            return false;
    }

    return true;
}

internal sealed record Signup(string Email, string Password);
internal sealed record HealthStatus(string Status);
internal sealed record InvoiceBody(string InvoiceId, decimal Amount);
internal sealed record PaymentResult(string InvoiceId, string TenantId, string UserId, string TraceId, string WorkerTrace);
internal sealed record OutboundCall(string InvoiceId, string? Traceparent, string? TraceId, string? CorrelationId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Signup))]
[JsonSerializable(typeof(HealthStatus))]
[JsonSerializable(typeof(InvoiceBody))]
[JsonSerializable(typeof(PaymentResult))]
[JsonSerializable(typeof(OutboundCall))]
internal partial class BillingJsonContext : JsonSerializerContext;

static class BillingTelemetry
{
    public static ActivitySource ActivitySource { get; } = new("Billing.Invoices");
}

sealed class BillingDb(DbContextOptions<BillingDb> options) : DbContext(options)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
}

sealed class Invoice
{
    public string Id { get; set; } = "";
    public decimal Amount { get; set; }
}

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

sealed class BillingExceptionHandler(ILogger<BillingExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        logger.LogError(exception, "Unhandled failure for {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
        await Results.Problem(
            title: "The request could not be completed.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
        ).ExecuteAsync(httpContext);
        return true;
    }
}

sealed record InvoiceJob(
    string InvoiceId,
    string TenantId,
    string UserId,
    string TraceId,
    string ParentSpanId,
    string CorrelationId,
    TaskCompletionSource<string> Completed);

sealed class InvoiceQueue
{
    private readonly Channel<InvoiceJob> _channel = Channel.CreateBounded<InvoiceJob>(20);
    public ChannelWriter<InvoiceJob> Writer => _channel.Writer;
    public ChannelReader<InvoiceJob> Reader => _channel.Reader;
}

sealed class InvoiceWorker(InvoiceQueue queue, ILogger<InvoiceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
            {
                var parentContext = new ActivityContext(
                    ActivityTraceId.CreateFromString(job.TraceId),
                    ActivitySpanId.CreateFromString(job.ParentSpanId),
                    ActivityTraceFlags.Recorded,
                    isRemote: true);

                using var activity = Log.Logger.StartActivity(
                    ActivityKind.Consumer,
                    parentContext,
                    LogEventLevel.Information,
                    "Send invoice {InvoiceId}",
                    job.InvoiceId);
                activity.AddProperty("TenantId", job.TenantId);
                activity.AddProperty("UserId", job.UserId);
                activity.AddProperty("CorrelationId", job.CorrelationId);

                using (logger.BeginScope(new Dictionary<string, object>
                {
                    ["TenantId"] = job.TenantId,
                    ["UserId"] = job.UserId,
                    ["CorrelationId"] = job.CorrelationId
                }))
                {
                    logger.LogInformation("Sending invoice {InvoiceId}", job.InvoiceId);
                }

                activity.Complete();
                job.Completed.TrySetResult(activity.Activity?.TraceId.ToString() ?? job.TraceId);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

sealed class OutboundCorrelationHandler : DelegatingHandler
{
    public static readonly HttpRequestOptionsKey<string> CorrelationIdOption = new("CorrelationId");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Activity.Current is { } activity)
        {
            request.Headers.TryAddWithoutValidation("X-Trace-Id", activity.TraceId.ToString());
            if (!request.Headers.Contains("traceparent"))
            {
                var flags = activity.Recorded ? "01" : "00";
                request.Headers.TryAddWithoutValidation(
                    "traceparent",
                    $"00-{activity.TraceId}-{activity.SpanId}-{flags}");
            }
        }

        if (request.Options.TryGetValue(CorrelationIdOption, out var correlationId))
            request.Headers.TryAddWithoutValidation("X-Correlation-ID", correlationId);

        return base.SendAsync(request, cancellationToken);
    }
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
        var end = text.IndexOfAny([' ', '', '
', '	']);
        var word = end < 0 ? text : text[..end];
        return word.ToUpperInvariant() switch
        {
            "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXEC" or "PRAGMA" or "CREATE" => word.ToUpperInvariant(),
            _ => command.CommandType.ToString().ToUpperInvariant()
        };
    }
}
```

## Output

The request spans and their children from the run above:

```text
[INF] trace=9f7e523be4fb72b675cbfea9e33b4fa7 span=d5fc71d62043660f │ Marked invoice inv_5 paid
[INF] trace=9f7e523be4fb72b675cbfea9e33b4fa7 span=8e14a07ef04270a8 │ Sending invoice inv_5
[INF] trace=9f7e523be4fb72b675cbfea9e33b4fa7 span=8e14a07ef04270a8 ├─ Send invoice inv_5 (1.526 ms)
[INF] trace=9f7e523be4fb72b675cbfea9e33b4fa7 span=d5fc71d62043660f ├─ Pay invoice (4.314 ms)
[INF] trace=9f7e523be4fb72b675cbfea9e33b4fa7 span=9c99357372e3a2bb └─ HTTP POST /invoices/inv_5/pay responded 200 (40.87 ms)
```

The payment response returned the same trace id for the request and the worker:

```json
{"invoiceId":"inv_5","tenantId":"ten_acme","userId":"user_ada","traceId":"9f7e523be4fb72b675cbfea9e33b4fa7","workerTrace":"9f7e523be4fb72b675cbfea9e33b4fa7"}
```

The loopback receipt call nested the client span and the receiving request span in one trace:

```text
[INF] trace=49942c62b830faa13f0e15b4ce2a12db span=374e38cc8bcc914e ├─ HTTP POST /internal/receipts/inv_3 responded 200 (1.354 ms)
[INF] trace=49942c62b830faa13f0e15b4ce2a12db span=d04e24cf87200ccf ├─ HTTP POST http://127.0.0.1:5180/internal/receipts/inv_3 (8.017 ms)
[INF] trace=49942c62b830faa13f0e15b4ce2a12db span=5c38c2e940d40da4 └─ HTTP GET /receipts/inv_3 responded 200 (23.675 ms)
```

The response body repeated the same ids the receipt client sent:

```json
{"invoiceId":"inv_3","traceparent":"00-49942c62b830faa13f0e15b4ce2a12db-5c38c2e940d40da4-01","traceId":"49942c62b830faa13f0e15b4ce2a12db","correlationId":"req_out.1"}
```

The EF Core query and the custom span it ran inside shared the request trace:

```text
[INF] trace=67c4e08551839345e88e30c7aadb0cd6 span=afadaf25a3a45b0b ├─ EF SELECT main (0.145 ms)
[INF] trace=67c4e08551839345e88e30c7aadb0cd6 span=968718459a8cbf5c ├─ Load invoice (113.844 ms)
[INF] trace=67c4e08551839345e88e30c7aadb0cd6 span=fe5f93d7277cb57d └─ HTTP GET /invoices/inv_7 responded 200 (119.087 ms)
```

The signup line stored `Password` as `****`. The literal password was not in the output:

```text
[INF] trace=70c6f9fa3333781a3fdcd654015c62a2 span=b9ceaab287816fda │ Signup {"Email":"ada@example.com","Password":"****"}
```

The failed invoice produced one error log, an Error request span, and a problem document whose `traceId` is a 32-character trace id:

```json
{"type":"https://tools.ietf.org/html/rfc9110#section-15.6.1","title":"The request could not be completed.","status":500,"traceId":"380c12e7701b641458adfa8a98b07dcc"}
```

The EF Core schema setup at startup also emits `EF PRAGMA`, `EF CREATE`, and `EF INSERT` spans; the excerpts above are from the requests that follow.

## Try the endpoints

```bash
curl -s -X POST http://127.0.0.1:5180/invoices/inv_5/pay \
  -H 'X-Tenant-Id: ten_acme' -H 'X-User-Id: user_ada' -H 'X-Correlation-ID: req_pay.1'

curl -s http://127.0.0.1:5180/invoices/inv_7 \
  -H 'X-Tenant-Id: ten_acme' -H 'X-User-Id: user_ada'

curl -s http://127.0.0.1:5180/receipts/inv_3 \
  -H 'X-Tenant-Id: ten_acme' -H 'X-User-Id: user_ada' -H 'X-Correlation-ID: req_out.1'

curl -s -o /dev/null -w '%{http_code}\n' -X POST http://127.0.0.1:5180/accounts/reset \
  -H 'Content-Type: application/json' -H 'X-Tenant-Id: ten_acme' -H 'X-User-Id: user_ada' \
  -d '{"email":"ada@example.com","password":"super-secret-value"}'

curl -s http://127.0.0.1:5180/invoices/boom \
  -H 'X-Tenant-Id: ten_acme' -H 'X-User-Id: user_ada'
```

## Related Topics

- See [SerilogTracing](/building-a-saas/logging/tracing)
- See [Production checklist](/building-a-saas/logging/production-checklist)
- See [Correlation](/building-a-saas/logging/correlation)
- See [Redaction](/building-a-saas/logging/redaction)
- See [Background work and cost](/building-a-saas/logging/background-work)
