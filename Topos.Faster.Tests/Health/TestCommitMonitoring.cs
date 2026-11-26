using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FASTER.core;
using NUnit.Framework;
using Testy;
using Topos.Internals;
using Topos.Logging.Console;

namespace Topos.Faster.Tests.Health;

[TestFixture]
public class TestCommitMonitoring : FixtureBase
{
    readonly ConsoleLoggerFactory _loggerFactory = new(LogLevel.Debug);

    ControllableCommitManager _commitManager;
    LogMonitor _monitor;
    FasterLog _log;

    protected override void SetUp()
    {
        base.SetUp();

        var directory = NewTempDirectory();
        var device = Using(Devices.CreateLogDevice(Path.Combine(directory, "log", "topic.log")));

        _commitManager = Using(new ControllableCommitManager(new DeviceLogCommitCheckpointManager(
            new LocalStorageNamedDeviceFactory(),
            new DefaultCheckpointNamingScheme(Path.Combine(directory, "commits")))));

        _log = Using(new FasterLog(new FasterLogSettings { LogDevice = device, LogCommitManager = _commitManager }));

        _monitor = Using(new LogMonitor("test/topic", _log, _loggerFactory.GetLogger(typeof(TestCommitMonitoring)), new LogMonitorSettings
        {
            CheckInterval = TimeSpan.FromMilliseconds(100),
            RetryCommitAfter = TimeSpan.FromMilliseconds(300),
            CommitStallThreshold = TimeSpan.FromSeconds(1),
            ProblemRelogInterval = TimeSpan.FromSeconds(1),
            ProgressLogInterval = TimeSpan.FromSeconds(1),
        }));

        // disposed first: never leave FASTER's commit worker blocked
        Using(new Unblocker(_commitManager));
    }

    class Unblocker(ControllableCommitManager commitManager) : IDisposable
    {
        public void Dispose() => commitManager.Unblock();
    }

    [Test]
    public async Task HangingCommit_TimesOutInProducer_IsReported_AndRecoversWhenCommitsWorkAgain()
    {
        var producer = CreateProducer(commitTimeout: TimeSpan.FromSeconds(1));

        _commitManager.Block();

        Assert.ThrowsAsync<TimeoutException>(() => producer.SendAsync("topic", "key", WaitHelper.NewMessage("hello")));

        await WaitHelper.WaitUntil(() => _monitor.GetProblems().Any(p => p.Component == LogMonitor.CommitComponent), TimeSpan.FromSeconds(10), "commit problem reported");

        Console.WriteLine(string.Join(Environment.NewLine, _monitor.GetProblems()));
        Assert.That(FasterLogHealth.IsHealthy, Is.False);
        Assert.That(_monitor.IsFatal, Is.False);

        _commitManager.Unblock();

        await WaitHelper.WaitUntil(() => !_monitor.GetProblems().Any(), TimeSpan.FromSeconds(10), "problem cleared");
        Assert.That(_log.CommittedUntilAddress, Is.EqualTo(_log.TailAddress));
    }

    [Test]
    public async Task FailingCommits_AreRetriedByMonitor_SoTheSendSucceeds()
    {
        var producer = CreateProducer(commitTimeout: TimeSpan.FromSeconds(30));

        // FASTER swallows these exceptions and loses the commit request - without the monitor's retries, the send would hang
        _commitManager.FailNext(3);

        await producer.SendAsync("topic", "key", WaitHelper.NewMessage("hello"));

        Assert.That(_commitManager.CommitCalls, Is.GreaterThanOrEqualTo(4));
        Assert.That(_log.CommittedUntilAddress, Is.EqualTo(_log.TailAddress));
    }

    FasterLogProducerImplementation CreateProducer(TimeSpan commitTimeout)
    {
        var serializer = new ProtobufLogEntrySerializer();
        var deviceManager = new SingleLogDeviceManager(_log);
        var eventExpirationHelper = Using(new EventExpirationHelper(_loggerFactory, deviceManager, serializer, []));
        var producer = Using(new FasterLogProducerImplementation(_loggerFactory, deviceManager, serializer, eventExpirationHelper, commitTimeout));
        producer.Initialize();
        return producer;
    }
}
