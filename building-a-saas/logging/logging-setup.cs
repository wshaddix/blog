#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Text.Json.Serialization;
using Serilog;

// Minimal Serilog hookup for the billing API.
// Save as logging-setup.cs and run: dotnet run logging-setup.cs

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateLogger();

try
{
    Log.Information("Starting the billing API");

    var builder = WebApplication.CreateBuilder(args);
    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.TypeInfoResolverChain.Insert(0, BillingJsonContext.Default));
    builder.Services.AddSerilog();

    var app = builder.Build();
    app.MapGet("/", () => Results.Ok(new ServiceStatus("billing", "ready")));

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
