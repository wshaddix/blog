---
title: Production checklist
order: 130
---

# Production checklist

Walk this list against the billing API before a deploy. Each item is implemented on the page linked beside it.

## The list

1. A bootstrap logger exists before the host is built, startup failures are logged as fatal, and `CloseAndFlushAsync` runs in `finally`. See [Bootstrap](/building-a-saas/logging/bootstrap).
2. `AddSerilog` is registered once. `Microsoft` and `System` are Warning. `Microsoft.Hosting.Lifetime` stays Information. See [ASP.NET Core integration](/building-a-saas/logging/aspnet-core).
3. Every line carries `Application`, the build version, the machine, the environment, and the process id, and `FromLogContext` is on.
4. There is one request completion line. Health checks do not emit one. The query string is not part of the path. See [Request logging](/building-a-saas/logging/request-logging).
5. `TraceId` from the current activity is the id you search. `X-Correlation-ID` is stored only when the value passes the length and character check, and it is echoed unchanged. See [Correlation](/building-a-saas/logging/correlation).
6. Outbound `HttpClient` calls continue `traceparent`. Jobs carry the trace, the tenant, and the user on the message. See [Background work](/building-a-saas/logging/background-work).
7. Tenant id and user id are on every line of a tenant request. A line never includes another tenant's payload. See [Tenants and users](/building-a-saas/logging/tenants).
8. Messages use templates. Hot paths use `[LoggerMessage]`. See [Structured logging](/building-a-saas/logging/structured-logging).
9. Passwords, tokens, connection strings, card data, and `Authorization` headers cannot be found in a test sink. A text formatter cannot be split into a forged second line. See [Redaction](/building-a-saas/logging/redaction).
10. Production stdout is compact JSON. A rolling file, if you keep one, has a size cap and a retention cap and sits behind the async sink. Seq is local only. OTLP is the export, with `service.name` set. `SelfLog` is enabled. See [Sinks](/building-a-saas/logging/sinks).
11. An unknown exception is logged once. The problem document carries the same trace id and does not carry the exception message. See [Exceptions](/building-a-saas/logging/exceptions).
12. Information logs are not written per row. Warnings on a sampled source are kept. See [Testing](/building-a-saas/logging/testing).

The [combined sample](/building-a-saas/logging/everything) is the same pipeline in one file: bootstrap, levels, enrichers, correlation, tenant, request logging, a worker that continues the trace, outbound headers, redaction of a signup password, and the exception handler.

## Related Topics

- See [Logging overview](/building-a-saas/logging/overview)
- See [Monitoring and operations](/building-a-saas/12-monitoring-operations/overview)
- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)
- See [Deployment](/building-a-saas/11-deployment/overview)
