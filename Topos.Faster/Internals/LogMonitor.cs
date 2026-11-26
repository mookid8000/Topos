using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FASTER.core;
using FASTER.devices;
using Topos.Extensions;
using Topos.Faster;
using Topos.Logging;

namespace Topos.Internals;

/// <summary>
/// Timing settings for <see cref="LogMonitor"/>. Defaults are meant for production; tests use shorter ones.
/// </summary>
class LogMonitorSettings
{
    /// <summary>How often the log's state is checked</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>When data has been waiting this long without being committed, a new commit is issued (to recover from transient commit failures)</summary>
    public TimeSpan RetryCommitAfter { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>When data has been waiting this long without being committed, the log is considered unhealthy</summary>
    public TimeSpan CommitStallThreshold { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often current problems are logged again (at ERROR level) while they persist</summary>
    public TimeSpan ProblemRelogInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>How often the log's progress (begin/committed/tail addresses) is logged at INFO level</summary>
    public TimeSpan ProgressLogInterval { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Watches a FasterLog and makes the failures FASTER otherwise hides visible: commits that stop making progress
/// (FASTER's commit worker swallows exceptions), a log that has entered its permanently failed state, and an Azure
/// storage device that has terminated itself (after which FASTER silently discards all writes).
/// Problems are logged at ERROR level and exposed via <see cref="FasterLogHealth"/>.
/// </summary>
class LogMonitor : IDisposable
{
    public const string CommitComponent = "commit";
    public const string LogFaultedComponent = "log";
    public const string StorageDeviceComponent = "storage-device";

    static readonly byte[] RetryCommitCookie = [];

    static readonly ConcurrentDictionary<FasterLog, LogMonitor> Monitors = new(ReferenceEqualityComparer.Instance);

    public static IEnumerable<LogMonitor> All => Monitors.Values;

    public static LogMonitor TryGet(FasterLog log) => log != null && Monitors.TryGetValue(log, out var monitor) ? monitor : null;

    readonly ConcurrentDictionary<string, FasterLogProblem> _problems = new();
    readonly CancellationTokenSource _cancellationTokenSource = new();
    readonly List<IDisposable> _registrations = new();
    readonly LogMonitorSettings _settings;
    readonly FasterLog _log;
    readonly ILogger _logger;
    readonly Task _worker;

    volatile bool _isFatal;

    public LogMonitor(string logName, FasterLog log, ILogger logger, LogMonitorSettings settings = null)
    {
        LogName = logName ?? throw new ArgumentNullException(nameof(logName));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settings = settings ?? new LogMonitorSettings();

        if (!FasterInternals.CanGetCannedException)
        {
            _logger.Warn("Could not find FasterLog's internal 'cannedException' field - a permanently failed log will only be detected by its commits stalling");
        }

        Monitors[log] = this;

        _logger.Info("FasterLog {logName} opened: {addresses}", LogName, FormatAddresses(log.BeginAddress, log.CommittedUntilAddress, log.TailAddress));

        _worker = Task.Run(RunAsync);
    }

    public string LogName { get; }

    /// <summary>
    /// Gets whether the log has a fatal problem, i.e. it can no longer be trusted to persist anything, and the process must be restarted
    /// </summary>
    public bool IsFatal => _isFatal;

    public IReadOnlyList<FasterLogProblem> GetProblems() => _problems.Values.ToList();

    public void ThrowIfFatal()
    {
        if (!_isFatal) return;

        var fatalProblem = _problems.Values.FirstOrDefault(p => p.IsFatal);

        throw new FasterLogUnhealthyException(
            $"The FasterLog {LogName} has a fatal problem and can no longer be used - the process must be restarted. Problem: {fatalProblem?.Description}",
            fatalProblem?.Exception);
    }

    /// <summary>
    /// Hooks into the Azure storage device's error handler, so that FASTER terminating the device is detected right away
    /// </summary>
    public void WatchAzureStorageDevice(AzureStorageDevice device)
    {
        if (device == null) throw new ArgumentNullException(nameof(device));

        var errorHandler = FasterInternals.GetStorageErrorHandler(device);

        if (errorHandler == null)
        {
            _logger.Warn("Could not get the storage error handler of the Azure storage device for log {logName} - termination of the device will only be detected by commits stalling", LogName);
            return;
        }

        void CheckTermination()
        {
            if (!errorHandler.IsTerminated || errorHandler.NormalTermination) return;

            ReportProblem(StorageDeviceComponent,
                "FASTER has terminated the Azure storage device after a storage error (lease lost, a storage operation hanging for more than 90 s, or a non-transient error - see the preceding 'FASTER !!!' log lines). " +
                "A terminated device never recovers, and FASTER silently discards all subsequent writes, so the log can no longer persist anything. The process must be restarted",
                exception: null, isFatal: true);
        }

        CheckTermination();

        lock (_registrations)
        {
            _registrations.Add(errorHandler.Token.Register(CheckTermination));
        }
    }

    public void ReportProblem(string component, string description, Exception exception = null, bool isFatal = false)
    {
        if (component == null) throw new ArgumentNullException(nameof(component));

        if (isFatal) _isFatal = true;

        var problem = new FasterLogProblem(LogName, component, description, isFatal, exception, DateTimeOffset.Now);

        var isNew = false;

        _problems.AddOrUpdate(component,
            _ =>
            {
                isNew = true;
                return problem;
            },
            (_, existing) =>
            {
                // a fatal problem stays as it was
                if (existing.IsFatal) return existing;

                // only log again when the problem escalates (the description may contain e.g. a duration that changes all the time)
                isNew = isFatal;

                // preserve the time the problem was first detected
                return new FasterLogProblem(LogName, component, description, isFatal, exception, existing.DetectedAt);
            });

        if (!isNew) return;

        if (exception != null)
        {
            _logger.Error(exception, "FasterLog {logName} problem detected: {problem}", LogName, problem);
        }
        else
        {
            _logger.Error("FasterLog {logName} problem detected: {problem}", LogName, problem);
        }

        FasterLogHealth.RaiseProblemDetected(problem, _logger);
    }

    public void ClearProblem(string component, bool logResolution = true)
    {
        if (!_problems.TryGetValue(component, out var existing)) return;

        // fatal problems cannot be cleared
        if (existing.IsFatal) return;

        if (_problems.TryRemove(new KeyValuePair<string, FasterLogProblem>(component, existing)) && logResolution)
        {
            _logger.Info("FasterLog {logName} problem resolved: {problem}", LogName, existing);
        }
    }

    async Task RunAsync()
    {
        var token = _cancellationTokenSource.Token;
        var lastCommitted = _log.CommittedUntilAddress;
        var lastCommitProgress = DateTimeOffset.Now;
        var lastProgressLog = DateTimeOffset.Now;
        var lastProblemLog = DateTimeOffset.Now;
        DateTimeOffset? pendingSince = null;

        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_settings.CheckInterval, token);

                var now = DateTimeOffset.Now;

                CheckForCannedException();

                var committed = _log.CommittedUntilAddress;
                var tail = _log.TailAddress;

                if (committed != lastCommitted)
                {
                    lastCommitted = committed;
                    lastCommitProgress = now;
                }

                if (tail <= committed)
                {
                    pendingSince = null;
                    ClearProblem(CommitComponent);
                }
                else
                {
                    pendingSince ??= now;

                    // the time that data has been waiting to be committed, without any commit progress
                    var waitingSince = pendingSince.Value > lastCommitProgress ? pendingSince.Value : lastCommitProgress;
                    var stalledFor = now - waitingSince;

                    if (stalledFor >= _settings.RetryCommitAfter && !_isFatal)
                    {
                        // FASTER loses a commit request when the commit fails, and it considers the address range
                        // "covered" anyway, so an ordinary Commit() would be a no-op, and nothing would ever commit
                        // the data. A commit with a cookie is always carried out, so we use an empty cookie (Topos
                        // does not use cookies). It is non-blocking.
                        _logger.Debug("Retrying commit of FasterLog {logName} (committed until {committedUntilAddress}, tail {tailAddress})", LogName, committed, tail);
                        _log.CommitStrongly(out _, out _, spinWait: false, cookie: RetryCommitCookie);
                    }

                    if (stalledFor >= _settings.CommitStallThreshold)
                    {
                        ReportProblem(CommitComponent,
                            $"{tail - committed} bytes (addresses {committed} to {tail}) have been waiting to be committed for {stalledFor:g} without any commit progress - events are NOT being persisted");
                    }
                }

                if (!_problems.IsEmpty && now - lastProblemLog >= _settings.ProblemRelogInterval)
                {
                    lastProblemLog = now;

                    foreach (var problem in _problems.Values)
                    {
                        _logger.Error("FasterLog {logName} still has problem: {problem}", LogName, problem);
                    }
                }

                if (now - lastProgressLog >= _settings.ProgressLogInterval)
                {
                    lastProgressLog = now;

                    _logger.Info("FasterLog {logName} progress: {addresses}", LogName, FormatAddresses(_log.BeginAddress, committed, tail));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // we're on our way out
            }
            catch (ObjectDisposedException)
            {
                // log was disposed underneath us
                return;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Unhandled exception in monitor for FasterLog {logName}", LogName);
            }
        }
    }

    static string FormatAddresses(long beginAddress, long committedUntilAddress, long tailAddress) =>
        $"begin address {beginAddress}, committed until {committedUntilAddress}, tail {tailAddress}";

    void CheckForCannedException()
    {
        if (_isFatal) return;

        var cannedException = FasterInternals.GetCannedException(_log);
        if (cannedException == null) return;

        ReportProblem(LogFaultedComponent,
            "FasterLog has entered its permanently failed state after a failed write to the storage device. All further commits will fail. The process must be restarted",
            cannedException, isFatal: true);
    }

    public void Dispose()
    {
        Monitors.TryRemove(new KeyValuePair<FasterLog, LogMonitor>(_log, this));

        lock (_registrations)
        {
            foreach (var registration in _registrations) registration.Dispose();
            _registrations.Clear();
        }

        _cancellationTokenSource.Cancel();

        if (!_worker.WaitSafe(TimeSpan.FromSeconds(4)))
        {
            _logger.Warn("Monitor for FasterLog {logName} did not stop within timeout", LogName);
        }

        _cancellationTokenSource.Dispose();
    }
}
