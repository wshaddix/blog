---
title: Logging
order: 1
---

# Logging

Capturing application behavior for debugging and monitoring.

## Why Structured Logging?

<!-- TODO: Structured vs text logs, queryability -->

## Logging in .NET

<!-- TODO: ILogger, log levels, scopes -->

## Serilog

<!-- TODO: Popular structured logging library -->

## Log Aggregation

<!-- TODO: Centralized logging, Azure Monitor, Seq -->

## Best Practices

<!-- TODO: What to log, sensitive data, performance -->

## Message templates

<!-- TODO: Named placeholders so a log line stays queryable -->

## Practical Examples

- See [Building a SaaS: Logging](/building-a-saas/logging/overview) - Serilog on the billing API
- See [SerilogTracing](/building-a-saas/logging/tracing) - Spans from ASP.NET Core, HttpClient, EF Core, and SQL Server in the same Serilog pipeline
- See [Building a SaaS: Monitoring](/building-a-saas/12-monitoring-operations/overview) - Metrics and alerting around those logs

## Related Topics

- See [Building a SaaS: Logging](/building-a-saas/logging/overview)
- See [Building a SaaS: Sinks](/building-a-saas/logging/sinks)
- See [Platform logging](/csharp/platform/logging)
- See [Sensitive data in logs](/csharp/security/sensitive-data-in-logs)

---

**Next:** [Metrics](/devops/monitoring/metrics)
