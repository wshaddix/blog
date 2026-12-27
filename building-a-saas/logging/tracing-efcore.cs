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
