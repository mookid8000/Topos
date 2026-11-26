using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FASTER.core;
using Topos.Consumer;
using Topos.Extensions;
using Topos.Internals;
using Topos.Logging;
using Topos.Serialization;

namespace Topos.Faster;

class FasterLogConsumerImplementation : IConsumerImplementation, IDisposable
{
    public static byte[] DummyData = [0xba, 0xda, 0x55];

    static readonly ByteArrayFasterEqualityComparer ByteArrayComparer = new();

    readonly CancellationTokenSource _cancellationTokenSource = new();
    readonly string _component = $"consumer-{Guid.NewGuid().ToString("N").Substring(0, 8)}";
    readonly ILogEntrySerializer _logEntrySerializer;
    readonly IConsumerDispatcher _consumerDispatcher;
    readonly IPositionManager _positionManager;
    readonly IDeviceManager _deviceManager;
    readonly List<string> _topics;
    readonly ILogger _logger;

    IReadOnlyList<Task> _workers;

    public FasterLogConsumerImplementation(ILoggerFactory loggerFactory, IDeviceManager deviceManager, ILogEntrySerializer logEntrySerializer, IEnumerable<string> topics, IConsumerDispatcher consumerDispatcher, IPositionManager positionManager)
    {
        if (loggerFactory == null) throw new ArgumentNullException(nameof(loggerFactory));
        if (topics == null) throw new ArgumentNullException(nameof(topics));
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _logEntrySerializer = logEntrySerializer ?? throw new ArgumentNullException(nameof(logEntrySerializer));
        _consumerDispatcher = consumerDispatcher ?? throw new ArgumentNullException(nameof(consumerDispatcher));
        _positionManager = positionManager ?? throw new ArgumentNullException(nameof(positionManager));
        _logger = loggerFactory.GetLogger(GetType());
        _topics = topics.ToList();
    }

    /// <summary>How long to wait for new data before checking the log's health again</summary>
    internal TimeSpan WaitTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to wait before checking the stored position again, when it has been rejected</summary>
    internal TimeSpan InvalidPositionRecheckInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Max delay between retries after errors</summary>
    internal TimeSpan MaxErrorBackoff { get; set; } = TimeSpan.FromSeconds(60);

    public void Start()
    {
        if (_workers != null) throw new InvalidOperationException("Cannot start FasterLog consumer more than once");

        _workers = _topics
            .Select(topic => Task.Run(() => RunWorker(topic)))
            .ToList();
    }

    async Task RunWorker(string topic)
    {
        var cancellationToken = _cancellationTokenSource.Token;
        var component = $"{_component}/{topic}";
        LogMonitor monitor = null;

        try
        {
            var log = _deviceManager.GetLog(topic);
            monitor = LogMonitor.TryGet(log);

            _logger.Debug("Starting FasterLog consumer task for topic {topic}", topic);

            var readAddress = await GetValidatedReadAddressAsync(topic, log, monitor, component, cancellationToken);

            var consecutiveFailures = 0;
            var loggedFatal = false;

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var iterator = log.Scan(readAddress, long.MaxValue, logger: new MicrosoftLoggerAdapter(_logger));

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        if (monitor?.IsFatal == true)
                        {
                            // entries "committed" after the log became fatally unhealthy may never have been persisted,
                            // so dispatching them could move the stored position beyond what survives a restart
                            if (!loggedFatal)
                            {
                                loggedFatal = true;
                                _logger.Error("FasterLog consumer for topic {topic} stopped dispatching at address {readAddress}, because the log has a fatal problem - the process must be restarted", topic, readAddress);
                            }

                            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                            continue;
                        }

                        while (iterator.GetNext(out var bytes, out _, out _, out var nextAddress))
                        {
                            if (monitor?.IsFatal == true) break;

                            if (ByteArrayComparer.Equals(ref bytes, ref DummyData))
                            {
                                readAddress = nextAddress;
                                continue;
                            }

                            var transportMessage = _logEntrySerializer.Deserialize(bytes);

                            var receivedTransportMessage = new ReceivedTransportMessage(
                                position: new Position(topic, 0, nextAddress),
                                headers: transportMessage.Headers,
                                body: transportMessage.Body
                            );

                            _consumerDispatcher.Dispatch(receivedTransportMessage);

                            readAddress = nextAddress;

                            if (consecutiveFailures > 0)
                            {
                                _logger.Info("FasterLog consumer for topic {topic} is making progress again after {count} failures", topic, consecutiveFailures);
                                consecutiveFailures = 0;
                                monitor?.ClearProblem(component);
                            }
                        }

                        await WaitForMoreDataAsync(iterator, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // we're on out way out
                    throw;
                }
                catch (Exception exception)
                {
                    consecutiveFailures++;

                    var delay = GetBackoff(consecutiveFailures);

                    _logger.Error(exception, "Error in FasterLog consumer for topic {topic} at address {readAddress} - retrying in {delay}",
                        topic, readAddress, delay);

                    if (consecutiveFailures >= 3)
                    {
                        monitor?.ReportProblem(component,
                            $"FasterLog consumer for topic '{topic}' has failed {consecutiveFailures} times in a row at address {readAddress}: {exception.Message}",
                            exception);
                    }

                    await Task.Delay(delay, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // we're on out way out
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "FasterLog consumer task for topic {topic} failed - it will NOT consume anything", topic);

            monitor?.ReportProblem(component, $"FasterLog consumer task for topic '{topic}' failed and will not consume anything: {exception.Message}", exception);
            return;
        }

        // this consumer is gone, so its problems are too
        monitor?.ClearProblem(component, logResolution: false);

        _logger.Debug("Stopped FasterLog consumer task for topic {topic}", topic);
    }

    TimeSpan GetBackoff(int consecutiveFailures)
    {
        var seconds = Math.Pow(2, Math.Min(consecutiveFailures - 1, 10));
        var delay = TimeSpan.FromSeconds(seconds);
        return delay < MaxErrorBackoff ? delay : MaxErrorBackoff;
    }

    /// <summary>
    /// Waits for more committed data, but never for long: when FasterLog has failed permanently, its iterators'
    /// WaitAsync spins forever without returning, so we must get back to check the log's health
    /// </summary>
    async Task WaitForMoreDataAsync(FasterLogScanIterator iterator, CancellationToken cancellationToken)
    {
        using var timeoutCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellationTokenSource.CancelAfter(WaitTimeout);

        try
        {
            await iterator.WaitAsync(timeoutCancellationTokenSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // timeout - that's ok
        }
    }

    async Task<long> GetValidatedReadAddressAsync(string topic, FasterLog log, LogMonitor monitor, string component, CancellationToken cancellationToken)
    {
        long? rejectedOffset = null;

        while (true)
        {
            var resumePosition = await GetResumePositionAsync(topic, cancellationToken);

            string problem;

            // once a position has been rejected, it stays rejected - the log's tail may pass it later, and then it would
            // look valid, even though it points into a record that was written after the position was stored
            if (rejectedOffset != null && resumePosition.Offset == rejectedOffset)
            {
                problem = $"The stored position {resumePosition.Offset} for topic '{topic}' is still the one that was rejected - please correct it";
            }
            else if (TryGetReadAddress(topic, resumePosition, log, out var readAddress, out problem))
            {
                if (rejectedOffset != null)
                {
                    monitor?.ClearProblem(component);
                }

                _logger.Info("FasterLog consumer task for topic {topic} will resume from {resumePosition} corresponding to {readAddress}",
                    topic, resumePosition, readAddress);

                return readAddress;
            }
            else
            {
                rejectedOffset = resumePosition.Offset;
            }

            if (monitor != null)
            {
                monitor.ReportProblem(component, problem);
            }

            _logger.Error("FasterLog consumer for topic {topic} will NOT consume: {problem}", topic, problem);

            await Task.Delay(InvalidPositionRecheckInterval, cancellationToken);
        }
    }

    bool TryGetReadAddress(string topic, Position resumePosition, FasterLog log, out long readAddress, out string problem)
    {
        problem = null;

        if (resumePosition.IsDefault)
        {
            readAddress = log.BeginAddress;
            return true;
        }

        if (resumePosition.IsOnlyNew)
        {
            readAddress = log.TailAddress;
            return true;
        }

        var offset = resumePosition.Offset;
        var beginAddress = log.BeginAddress;
        var committedUntilAddress = log.CommittedUntilAddress;

        if (offset < beginAddress)
        {
            _logger.Warn("The stored position {offset} for topic {topic} is before the beginning of the log ({beginAddress}), i.e. the events in between have been truncated - resuming from the beginning",
                offset, topic, beginAddress);

            readAddress = beginAddress;
            return true;
        }

        if (offset > committedUntilAddress)
        {
            readAddress = -1;
            problem = $"The stored position {offset} for topic '{topic}' is beyond the end of the log, which is at address {committedUntilAddress}. " +
                      "This means that the log has lost data at its end (e.g. because it was recovered from an older commit) or has been replaced, and new events will be written at addresses that have already been consumed. " +
                      $"The consumer will not consume anything until the position has been corrected: set it to an address that is the start of a record, e.g. the end of the log at startup ({committedUntilAddress}) to continue with the events written from now on, or reset it to replay everything";
            return false;
        }

        if (offset == committedUntilAddress)
        {
            readAddress = offset;
            return true;
        }

        if (!TryValidateRecordsAt(log, offset, out var reason))
        {
            readAddress = -1;
            problem = $"The stored position {offset} for topic '{topic}' does not point to a valid record ({reason}). " +
                      "This probably means that the log was recovered from an older commit, and its addresses have been reused, so the position now points into the middle of a record. " +
                      "The consumer will not consume anything until the position has been corrected: set it to an address that is the start of a record, or reset it to replay everything";
            return false;
        }

        readAddress = offset;
        return true;
    }

    /// <summary>
    /// Heuristic check that the given address is the start of a record: the first couple of records read from it must
    /// look like serialized log entries and deserialize without errors
    /// </summary>
    bool TryValidateRecordsAt(FasterLog log, long address, out string reason)
    {
        const int recordsToCheck = 2;

        try
        {
            using var iterator = log.Scan(address, long.MaxValue);

            for (var counter = 0; counter < recordsToCheck; counter++)
            {
                if (!iterator.GetNext(out var bytes, out _, out var currentAddress, out _)) break;

                if (ByteArrayComparer.Equals(ref bytes, ref DummyData)) continue;

                // a serialized entry is empty or starts with the tag of field 1 (headers) or field 2 (body)
                if (bytes.Length > 0 && bytes[0] != 0x0a && bytes[0] != 0x12)
                {
                    reason = $"the record at address {currentAddress} starts with byte 0x{bytes[0]:x2}, which is not how a log entry starts";
                    return false;
                }

                _logEntrySerializer.Deserialize(bytes);
            }

            reason = null;
            return true;
        }
        catch (Exception exception)
        {
            reason = $"reading from it failed: {exception.Message}";
            return false;
        }
    }

    async Task<Position> GetResumePositionAsync(string topic, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var position = await _positionManager.GetAsync(topic, partition: 0);

                return position ?? Position.Default(topic, partition: 0);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Error when trying to get resume position for topic {topic} - waiting a while before trying again", topic);
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }

    public void Dispose()
    {
        try
        {
            // not initialized or already disposed? who cares
            if (_workers == null) return;

            _logger.Info("Disposing FasterLog consumer");

            _cancellationTokenSource.Cancel();

            var timeout = TimeSpan.FromSeconds(4);

            if (!Task.WhenAll(_workers.ToArray()).WaitSafe(timeout))
            {
                _logger.Warn("One or more background consumer tasks did not exit within timeout of {timeout}", timeout);
            }
        }
        finally
        {
            _workers = null;
            _cancellationTokenSource?.Dispose();
        }
    }
}
