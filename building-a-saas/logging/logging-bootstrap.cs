#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json.Serialization;
using Serilog;

// Two-stage startup: a bootstrap logger exists before the host is built.
// Save as logging-bootstrap.cs and run: dotnet run logging-bootstrap.cs
// Set FAIL_STARTUP=1 to see a startup failure flushed before the process exits.

Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    Log.Information("Bootstrap logger is ready");

    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console());

    if (Environment.GetEnvironmentVariable("FAIL_STARTUP") == "1")
        throw new InvalidOperationException("Billing connection string is missing.");

    var app = builder.Build();
    app.MapGet("/", () => Results.Ok(new ServiceStatus("billing", "ready")));
    Log.Information("Billing API is listening");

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

internal sealed record ServiceStatus(string Service, string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ServiceStatus))]
internal partial class BillingJsonContext : JsonSerializerContext;
