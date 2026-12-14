#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1
#:package Serilog.Enrichers.Environment@3.0.1
#:package Serilog.Enrichers.Process@3.0.0

using System.Reflection;
using System.Text.Json.Serialization;
using Serilog;
using Serilog.Events;

// Levels, enrichers, and code configuration for the billing API.
// Save as logging-aspnet.cs and run: dotnet run logging-aspnet.cs
// The same pipeline can be loaded from appsettings.json with ReadFrom.Configuration.
// That JSON is shown on the ASP.NET Core page. This file stays runnable on its own.

var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0";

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
        .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
        .MinimumLevel.Override("System", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithEnvironmentName()
        .Enrich.WithProcessId()
        .Enrich.WithProperty("Application", "Billing")
        .Enrich.WithProperty("Version", version)
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}"));

    var app = builder.Build();
    app.MapGet("/invoices/{invoiceId}", (string invoiceId, ILoggerFactory loggerFactory) =>
    {
        var logger = loggerFactory.CreateLogger("Billing.Invoices");
        logger.LogInformation("Loaded invoice {InvoiceId}", invoiceId);
        return Results.Ok(new InvoiceBody(invoiceId));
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

internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
