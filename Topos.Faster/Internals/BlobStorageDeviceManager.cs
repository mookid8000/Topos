using System;
using System.Collections.Concurrent;
using FASTER.core;
using FASTER.devices;
using Topos.Consumer;
using Topos.Faster;
using Topos.Helpers;
using Topos.Logging;
#pragma warning disable 1998

namespace Topos.Internals;

class BlobStorageDeviceManager : IInitializable, IDisposable, IDeviceManager
{
    readonly ConcurrentDictionary<string, Lazy<FasterLog>> _logs = new();
    readonly Disposables _disposables = new();
    readonly LogMonitorSettings _monitorSettings;
    readonly string _connectionString;
    readonly string _containerName;
    readonly ILogger _logger;

    public BlobStorageDeviceManager(ILoggerFactory loggerFactory, string connectionString, string containerName, LogMonitorSettings monitorSettings = null)
    {
        if (loggerFactory == null) throw new ArgumentNullException(nameof(loggerFactory));
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _containerName = containerName ?? throw new ArgumentNullException(nameof(containerName));
        _monitorSettings = monitorSettings;

        if (!AzureBlobsHelper.IsValidConnectionString(_connectionString))
        {
            // do not include the connection string in the exception - it contains the account key
            throw new ArgumentException("The connection string does not look like a valid Azure storage connection string (expected either UseDevelopmentStorage=true or AccountName=...;AccountKey=...)");
        }

        _logger = loggerFactory.GetLogger(GetType());
    }

    public void Initialize()
    {
        _logger.Info("Initializing Azure Blobs device manager for container {containerName}", _containerName);
    }

    public FasterLog GetLog(string topic) => _logs.GetOrAdd(topic, _ => new Lazy<FasterLog>(() => InitializeLog(topic))).Value;

    FasterLog InitializeLog(string topic)
    {
        var deviceKey = $"Type=Device;ConnectionString={_connectionString};ContainerName={_containerName};Topic={topic}";
        var managerKey = $"Type=Manager;ConnectionString={_connectionString};ContainerName={_containerName};Topic={topic}";
        var logKey = $"Type=Log;ConnectionString={_connectionString};ContainerName={_containerName};Topic={topic}";

        var loggerAdapter = new MicrosoftLoggerAdapter(_logger);
        var directoryName = SanitizeTopicName(topic);
        var logName = $"{_containerName}/{directoryName}";

        var pooledDevice = SingletonPool.GetInstance(deviceKey, () =>
        {
            _logger.Debug("Initializing singleton Azure Blobs device for {logName}", logName);

            if (new AzureBlobsHelper(_connectionString).CreateContainerIfNotExists(_containerName))
            {
                _logger.Info("Successfully created blob container {containerName}", _containerName);
            }

            return new AzureStorageDevice(
                connectionString: _connectionString,
                containerName: _containerName,
                directoryName: directoryName,
                blobName: "data",
                logger: loggerAdapter,
                underLease: true
            );
        });

        _disposables.Add(pooledDevice);

        var device = pooledDevice.Instance;

        var pooledCommitManager = SingletonPool.GetInstance(managerKey, () =>
        {
            _logger.Debug("Initializing singleton Azure Blobs commit manager for {logName}", logName);

            return new AzureBlobLogCommitManager(_connectionString, _containerName, directoryName, _logger);
        });

        _disposables.Add(pooledCommitManager);

        var commitManager = pooledCommitManager.Instance;

        var pooledLog = SingletonPool.GetInstance(logKey, () =>
        {
            _logger.Debug("Initializing singleton log instance for {logName}", logName);

            var settings = new FasterLogSettings
            {
                LogCommitManager = commitManager,
                LogDevice = device,
                PageSizeBits = 23   //< page size is 2^23 = 8 MB
            };

            var log = new FasterLog(settings, logger: loggerAdapter);

            if (commitManager.RecoveryReadFailures > 0)
            {
                log.Dispose();

                // FASTER silently falls back to an older commit when it cannot read the latest one, which would rewind
                // the log and make it overwrite data - refuse to go on, a restart will probably fix it
                throw new FasterLogUnhealthyException(
                    $"Could not read {commitManager.RecoveryReadFailures} commit(s) of the FasterLog {logName} because of storage errors (see the preceding log lines), so the log might have been recovered from an older commit. Refusing to use the log - please check that the storage is reachable, and restart");
            }

            var monitor = new LogMonitor(logName, log, _logger, _monitorSettings);
            monitor.WatchAzureStorageDevice(device);

            // never persist a commit after the device has been terminated (its writes are fake from then on)
            commitManager.BeforeCommit = monitor.ThrowIfFatal;

            var monitoredLog = new MonitoredLog(log, monitor);

            try
            {
                monitoredLog.InitializeIfEmpty(topic, _logger);
            }
            catch
            {
                monitoredLog.Dispose();
                throw;
            }

            return monitoredLog;
        });

        _disposables.Add(pooledLog);

        _logger.Debug("Singleton pool contains {count} keys with refcount > 0", SingletonPool.ActiveKeys.Count);

        return pooledLog.Instance.Log;
    }

    static string SanitizeTopicName(string topic) => topic;

    public void Dispose() => _disposables.Dispose();
}
