#:sdk Microsoft.NET.Sdk.Web
#:package Serilog.AspNetCore@11.0.1
#:package System.Text.Json@11.0.1

using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Serilog;
using Serilog.Events;

// Log an unknown failure once, and return a problem document that carries the trace id.
// Save as logging-exceptions.cs and run: dotnet run logging-exceptions.cs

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
        .WriteTo.Console());

    builder.Services.AddProblemDetails(options =>
    {
        options.CustomizeProblemDetails = context =>
        {
            context.ProblemDetails.Extensions["traceId"] =
                Activity.Current?.TraceId.ToString() ?? context.HttpContext.TraceIdentifier;
        };
    });
    builder.Services.AddExceptionHandler<BillingExceptionHandler>();

    var app = builder.Build();
    app.UseSerilogRequestLogging();
    app.UseExceptionHandler();

    app.MapGet("/invoices/{invoiceId}", (string invoiceId) =>
    {
        if (invoiceId == "missing")
            return Results.Problem(
                title: "Invoice was not found.",
                statusCode: StatusCodes.Status404NotFound,
                extensions: new Dictionary<string, object?>
                {
                    ["traceId"] = Activity.Current?.TraceId.ToString()
                });

        if (invoiceId == "boom")
            throw new InvalidOperationException("The payment provider timed out.");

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

sealed class BillingExceptionHandler(ILogger<BillingExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;
        logger.LogError(
            exception,
            "Unhandled failure for {Method} {Path}",
            httpContext.Request.Method,
            httpContext.Request.Path);

        await Results.Problem(
            title: "The request could not be completed.",
            statusCode: StatusCodes.Status500InternalServerError,
            extensions: new Dictionary<string, object?> { ["traceId"] = traceId }
        ).ExecuteAsync(httpContext);

        return true;
    }
}

internal sealed record InvoiceBody(string InvoiceId);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(InvoiceBody))]
internal partial class BillingJsonContext : JsonSerializerContext;
