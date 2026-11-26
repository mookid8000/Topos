# Topos.Faster

Provides an Microsoft FASTER-based "broker" implementation for Topos.

Configure it by going

```csharp
using var producer = Configure
    .Producer(c => c.UseFileSystem(@"C:\data\my-event-data"))
    .(...)
    .Create();
```

or

```csharp
using var consumer = Configure
    .Consumer("default-group", c => c.UseFileSystem(@"C:\data\my-event-data"))
    .(...)
    .Start();
```

Use `UseAzureStorage(connectionString, containerName)` instead of `UseFileSystem(...)` to store the log in Azure page blobs.

## Health

FASTER can get into states where it no longer persists anything, but without throwing or logging anything that
makes it obvious. Topos watches each log and makes these states visible:

* Problems are logged at ERROR level when detected, and again every minute while they last
* The log's progress (begin address, committed until, tail) is logged at INFO level every 5 minutes
* The current problems are available via the static `FasterLogHealth` class

Some problems are **fatal**: when FASTER has terminated its Azure storage device (after losing its blob lease, a storage
operation hanging for more than 90 seconds, or a non-transient storage error), the device never recovers, and FASTER
discards all writes while reporting them as successful. Topos then fails all sends with `FasterLogUnhealthyException`,
stops dispatching to consumers, and refuses to persist commits - but only a restart of the process makes the log usable
again. **You should therefore make the process restart when a fatal problem occurs**, e.g. by failing a liveness
probe:

```csharp
// e.g. in an ASP.NET Core health check used for the liveness probe
return FasterLogHealth.HasFatalProblems
    ? HealthCheckResult.Unhealthy(string.Join("; ", FasterLogHealth.GetProblems()))
    : HealthCheckResult.Healthy();
```

or by subscribing to `FasterLogHealth.ProblemDetected` and stopping the application when `problem.IsFatal` is true.

Non-fatal problems (`FasterLogHealth.IsHealthy` is false) are e.g. commits that have not made progress for 2 minutes
(Topos retries them automatically), or a consumer that cannot consume (see below). They might go away by themselves,
so they're better suited for alerting/readiness than for restarting.

## Producer

Sends complete when the messages have been committed. If that does not happen within the commit timeout (default: 60 s),
the send fails with a `TimeoutException`. The messages may still be persisted later, so treat it like any other failed
send (retrying may result in duplicates). The timeout can be changed:

```csharp
Configure.Producer(c => c.UseAzureStorage(connectionString, containerName).SetCommitTimeout(TimeSpan.FromSeconds(30)))
```

## Consumer

At startup, the consumer validates its stored position. If the position is beyond the end of the log, or does not point
to the start of a record, the consumer does **not** consume anything, and it reports a problem. This happens when the
log has lost data at its end (e.g. it was recovered from an older commit) or has been replaced: new events are then
written at addresses that have already been consumed. Correct the stored position (to a record boundary, e.g. the
end of the log at startup, which is logged when the log is opened, or reset it to replay everything), and the consumer
picks it up within a minute. A position before the beginning of the log (because events have been truncated)
resumes from the beginning, with a warning.

