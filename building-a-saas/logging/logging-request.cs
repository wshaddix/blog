#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1
#:package Serilog.Expressions@5.1.1

using System.Text.Json.Serialization;
using Serilog;
using Serilog.Events;

// One completion line per HTTP request, with health checks left quiet.
// Save as logging-request.cs and run: dotnet run logging-request.cs

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .Enrich.FromLogContext()
        .Filter.ByExcluding("RequestPath like '/health%'")
        .WriteTo.Console());

    var app = builder.Build();

    app.Use(async (context, next) =>
    {
        context.Items["TenantId"] = context.Request.Headers.TryGetValue("X-Tenant-Id", out var tenant)
            && !string.IsNullOrWhiteSpace(tenant)
            ? tenant.ToString()
            : "anonymous";
        context.Items["UserId"] = "user_demo";
        await next();
    });

    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
        options.IncludeQueryInRequestPath = false;
        options.GetLevel = (httpContext, elapsed, exception) =>
        {
            if (httpContext.Request.Path.StartsWithSegments("/health"))
                return LogEventLevel.Verbose;

            if (exception is not null || httpContext.Response.StatusCode >= 500)
                return LogEventLevel.Error;

            if (httpContext.Response.StatusCode >= 400 || elapsed >= 1000)
                return LogEventLevel.Warning;

            return LogEventLevel.Information;
        };
        options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
        {
            diagnosticContext.Set("TenantId", httpContext.Items["TenantId"]);
            diagnosticContext.Set("UserId", httpContext.Items["UserId"]);
            diagnosticContext.Set("EndpointName", httpContext.GetEndpoint()?.DisplayName);
            diagnosticContext.Set("ClientIp", httpContext.Connection.RemoteIpAddress?.ToString());
        };
    });

    app.MapGet("/health", () => Results.Ok(new ProbeStatus("Healthy")));
    app.MapGet("/invoices/{invoiceId}", (string invoiceId) => Results.Ok(new InvoiceBody(invoiceId)));
    app.MapGet("/slow", async () =>
    {
        await Task.Delay(1100);
        return Results.Ok(new ProbeStatus("slow"));
    });
    app.MapGet("/missing", () => Results.NotFound());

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

internal sealed record ProbeStatus(string Status);
internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProbeStatus))]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
