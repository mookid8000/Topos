using System;
using System.Collections.Concurrent;
using System.IO;
using FASTER.core;
using Topos.Consumer;
using Topos.Faster;
using Topos.Helpers;
using Topos.Logging;
#pragma warning disable 1998

namespace Topos.Internals;

class FileSystemDeviceManager : IInitializable, IDisposable, IDeviceManager
{
    readonly ConcurrentDictionary<string, Lazy<FasterLog>> _logs = new();
    readonly Disposables _disposables = new();
    readonly LogMonitorSettings _monitorSettings;
    readonly string _directoryPath;
    readonly ILogger _logger;

    public FileSystemDeviceManager(ILoggerFactory loggerFactory, string directoryPath, LogMonitorSettings monitorSettings = null)
    {
        if (loggerFactory == null) throw new ArgumentNullException(nameof(loggerFactory));
        _directoryPath = directoryPath ?? throw new ArgumentNullException(nameof(directoryPath));
        _monitorSettings = monitorSettings;
        _logger = loggerFactory.GetLogger(GetType());
    }

    public void Initialize()
    {
        _logger.Info("Initializing device manager with directory {directoryPath}", _directoryPath);

        EnsureDirectoryExists(_directoryPath);
    }

    public FasterLog GetLog(string topic) => _logs.GetOrAdd(topic, _ => new Lazy<FasterLog>(() => InitializeLog(_directoryPath, topic))).Value;

    FasterLog InitializeLog(string directoryPath, string topic)
    {
        var deviceKey = $"Type=Device;Directory={directoryPath};Topic={topic}";
        var logKey = $"Type=Log;Directory={directoryPath};Topic={topic}";

        var pooledDevice = SingletonPool.GetInstance(deviceKey, () =>
        {
            _logger.Debug("Initializing singleton file system device with key {key}", deviceKey);

            var logDirectory = Path.Combine(directoryPath, topic);

            EnsureDirectoryExists(logDirectory);

            var filePath = Path.Combine(logDirectory, $"{topic}.log");
            
            return Devices.CreateLogDevice(filePath, recoverDevice: true);
        });

        _disposables.Add(pooledDevice);

        var device = pooledDevice.Instance;

        var pooledLog = SingletonPool.GetInstance(logKey, () =>
        {
            _logger.Debug("Initializing singleton log instance with key {key}", logKey);

            var settings = new FasterLogSettings
            {
                LogDevice = device,
                PageSizeBits = 23   //< page size is 2^23 = 8 MB
            };

            var log = new FasterLog(settings, logger: new MicrosoftLoggerAdapter(_logger));
            var monitor = new LogMonitor(Path.Combine(directoryPath, topic), log, _logger, _monitorSettings);

            return new MonitoredLog(log, monitor);
        });

        _disposables.Add(pooledLog);

        // do not log the keys - the pool is process-wide, and keys of Azure logs contain the storage account key
        _logger.Debug("Singleton pool contains {count} keys with refcount > 0", SingletonPool.ActiveKeys.Count);

        return pooledLog.Instance.Log;
    }

    void EnsureDirectoryExists(string directoryPath)
    {
        if (Directory.Exists(directoryPath)) return;

        try
        {
            _logger.Debug("Creating directory {directoryPath}", directoryPath);

            Directory.CreateDirectory(directoryPath);
        }
        catch
        {
            if (!Directory.Exists(directoryPath))
            {
                throw;
            }
        }
    }

    public void Dispose() => _disposables.Dispose();
}