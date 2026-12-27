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
