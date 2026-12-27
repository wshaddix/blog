---
title: Production checklist
order: 10
---

# Production checklist

Walk this list against the billing API before a deploy. Each item is implemented on the page linked beside it.

## The list

1. A bootstrap logger exists before the host is built, startup failures are logged as fatal, and `CloseAndFlushAsync` runs in `finally`. See [Bootstrap](/building-a-saas/logging/bootstrap).
2. `AddSerilog` is registered once. `Microsoft` and `System` are Warning. `Microsoft.Hosting.Lifetime` stays Information. See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core).
3. Every line carries `Application`, the build version, the machine, the environment, and the process id, and `FromLogContext` is on.
4. There is one request completion line. With SerilogTracing it is the ASP.NET Core request span; do not also register `UseSerilogRequestLogging`. Health checks do not emit one. The query string is not part of the path. See [Request logging](/building-a-saas/logging/request-logging) and [SerilogTracing](/building-a-saas/logging/tracing#aspnet-core-request-spans).
5. `TraceId` from the current activity is the id you search. `X-Correlation-ID` is stored only when the value passes the length and character check, and it is echoed unchanged. See [Correlation](/building-a-saas/logging/correlation).
6. A `SerilogTracing` listener is created once after the logger, kept alive for the process lifetime, and disposed after the final flush. `TraceToSharedLogger()` follows the bootstrap-to-final logger replacement. See [SerilogTracing](/building-a-saas/logging/tracing#setup).
7. Outbound `HttpClient` calls produce a child span and continue `traceparent` on a real socket. Jobs carry the trace, the tenant, and the user on the message, and the worker continues the trace with a parent `ActivityContext`. See [SerilogTracing](/building-a-saas/logging/tracing#httpclient) and [Background work](/building-a-saas/logging/background-work).
8. EF Core, SQL Server, and custom `ActivitySource` spans appear under the request span. EF Core uses the `Microsoft.EntityFrameworkCore` diagnostic bridge; SQL Server registers `SqlClientCommands()`. Span tags include the tenant and user where the request has them. See [SerilogTracing](/building-a-saas/logging/tracing#ef-core).
9. Tenant id and user id are on every line of a tenant request. A line never includes another tenant's payload. See [Tenants and users](/building-a-saas/logging/tenants).
10. Messages use templates. Hot paths use `[LoggerMessage]`. See [Structured logging](/building-a-saas/logging/structured-logging).
11. Passwords, tokens, connection strings, card data, and `Authorization` headers cannot be found in a test sink. See [Redaction](/building-a-saas/logging/redaction).
12. Production stdout is compact JSON. A rolling file, if you keep one, has a size cap and a retention cap and sits behind the async sink. Seq is local only. OTLP is the export, with `service.name` set; spans go to the collector's traces endpoint. `SelfLog` is enabled. A text formatter cannot be split into a forged second line. See [Sinks](/building-a-saas/logging/sinks).
13. An unknown exception is logged once. The problem document carries the same trace id and does not carry the exception message. See [Exceptions](/building-a-saas/logging/exceptions).
14. Information logs are not written per row. Warnings on a sampled source are kept. Trace sampling is configured on the listener; sampled-out traces still write their ordinary log events with ids. Broad `Microsoft`/`System` level overrides do not accidentally hide the spans you need. The listener initial level for `Microsoft.AspNetCore` is Warning, matching that override, so a request is not logged as a bare HTTP method. See [Testing](/building-a-saas/logging/testing) and [SerilogTracing](/building-a-saas/logging/tracing#the-line-that-says-only-post).

The [combined sample](/building-a-saas/logging/everything) is the same pipeline in one file: bootstrap, levels, enrichers, correlation, tenant, SerilogTracing request spans, `HttpClient` and EF Core spans, SQL Server instrumentation registration, a custom `ActivitySource`, a worker that continues the trace, outbound headers, redaction of a signup password, and the exception handler.

## Related Topics

- See [Logging overview](/building-a-saas/logging/overview)
- See [Monitoring and operations](/building-a-saas/12-monitoring-operations/overview)
- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)
- See [Deployment](/building-a-saas/11-deployment/overview)
