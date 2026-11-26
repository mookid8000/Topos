using System;
using FASTER.core;
using Topos.Faster;
using Topos.Logging;

namespace Topos.Internals;

/// <summary>
/// A FasterLog together with its <see cref="LogMonitor"/> - this is what is kept in the singleton pool
/// </summary>
class MonitoredLog : IDisposable
{
    static readonly TimeSpan InitializationCommitTimeout = TimeSpan.FromSeconds(60);

    public MonitoredLog(FasterLog log, LogMonitor monitor)
    {
        Log = log ?? throw new ArgumentNullException(nameof(log));
        Monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    }

    public FasterLog Log { get; }

    public LogMonitor Monitor { get; }

    /// <summary>
    /// Writes the dummy entry to an empty log, so it is initialized. Fails if the commit does not complete in time
    /// (FasterLog's own blocking commit would wait forever if storage does not work).
    /// </summary>
    public void InitializeIfEmpty(string topic, ILogger logger)
    {
        if (Log.CommittedUntilAddress != Log.BeginAddress)
        {
            logger.Debug("Detected log for topic {topic} was already initialized", topic);
            return;
        }

        logger.Debug("Detected un-initialized log for topic {topic} - will write dummy data", topic);

        Log.Enqueue(FasterLogConsumerImplementation.DummyData);

        if (!Log.CommitAsync().AsTask().Wait(InitializationCommitTimeout))
        {
            throw new TimeoutException($"Could not commit initial entry to the FasterLog for topic '{topic}' within {InitializationCommitTimeout} - please check that the storage is reachable");
        }
    }

    public void Dispose()
    {
        try
        {
            Monitor.Dispose();
        }
        finally
        {
            Log.Dispose();
        }
    }
}
