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
    "{@m}{#if IsSpan()} ({Milliseconds(Elapsed()):0.###} ms){#end}\n{@x}",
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
        var end = text.IndexOfAny([' ', '\r', '\n', '\t']);
        var word = end < 0 ? text : text[..end];
        return word.ToUpperInvariant() switch
        {
            "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "EXEC" or "PRAGMA" or "CREATE" => word.ToUpperInvariant(),
            _ => command.CommandType.ToString().ToUpperInvariant()
        };
    }
}
