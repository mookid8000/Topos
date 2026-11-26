using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Azure.Storage.Blobs.Specialized;
using FASTER.core;
using FASTER.devices;
using NUnit.Framework;
using Testy;
using Topos.Consumer;
using Topos.Faster.Tests.Factories;
using Topos.Internals;
using Topos.Logging.Console;

namespace Topos.Faster.Tests.Health;

[TestFixture]
public class TestAzureStorageHealth : FixtureBase
{
    const string ConnectionString = BlobStorageDeviceManagerFactory.StorageConnectionString;

    readonly ConsoleLoggerFactory _loggerFactory = new(LogLevel.Debug);

    string _containerName;

    protected override void SetUp()
    {
        base.SetUp();

        _containerName = Guid.NewGuid().ToString("N");
        Using(new StorageContainerDeleter(_containerName));
        new AzureBlobsHelper(ConnectionString).CreateContainerIfNotExists(_containerName);
    }

    [Test]
    public void FasterInternalsCanBeFound()
    {
        Assert.That(FasterInternals.CanGetCannedException, Is.True, "Could not find FasterLog.cannedException - was FASTER updated?");
        Assert.That(FasterInternals.CanGetStorageErrorHandler, Is.True, "Could not find AzureStorageDevice.StorageErrorHandler - was FASTER updated?");
    }

    [Test]
    public async Task CommitManager_RoundtripsCommits_AndKeepsTheTwoLatest()
    {
        var commitManager = new AzureBlobLogCommitManager(ConnectionString, _containerName, "topic", Logger());

        for (var commitNum = 1; commitNum <= 5; commitNum++)
        {
            commitManager.Commit(0, 100 * commitNum, Encoding.UTF8.GetBytes($"metadata {commitNum}"), commitNum, forceWriteMetadata: false);
        }

        await WaitHelper.WaitUntil(() => commitManager.ListCommits().Count() == 2, TimeSpan.FromSeconds(10), "only two commits left");

        Assert.That(commitManager.ListCommits(), Is.EqualTo(new long[] { 5, 4 }));
        Assert.That(Encoding.UTF8.GetString(commitManager.GetCommitMetadata(5)), Is.EqualTo("metadata 5"));
        Assert.That(Encoding.UTF8.GetString(commitManager.GetCommitMetadata(4)), Is.EqualTo("metadata 4"));
    }

    [Test]
    public void CommitManager_CanReadCommitWrittenAsPageBlob()
    {
        // FASTER's own commit manager writes commits to (512 GiB) page blobs
        var metadata = Encoding.UTF8.GetBytes("legacy metadata");
        var content = new byte[512];
        BitConverter.TryWriteBytes(content.AsSpan(0, 4), metadata.Length);
        metadata.CopyTo(content, 4);

        var pageBlob = new AzureBlobsHelper(ConnectionString).GetBlobContainerClient(_containerName).GetPageBlobClient("topic/log-commits/commit.7.0");
        pageBlob.Create(1024 * 1024);
        pageBlob.UploadPages(new System.IO.MemoryStream(content), 0);

        var commitManager = new AzureBlobLogCommitManager(ConnectionString, _containerName, "topic", Logger());

        Assert.That(commitManager.ListCommits(), Is.EqualTo(new long[] { 7 }));
        Assert.That(Encoding.UTF8.GetString(commitManager.GetCommitMetadata(7)), Is.EqualTo("legacy metadata"));
    }

    [Test]
    public void CommitManager_ThrowsWhenCommitCannotBeWritten()
    {
        // nothing listens on port 9
        const string unreachable = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://127.0.0.1:9/devstoreaccount1;";

        var commitManager = new AzureBlobLogCommitManager(unreachable, _containerName, "topic", Logger(), operationTimeout: TimeSpan.FromSeconds(3));

        Assert.That(() => commitManager.Commit(0, 100, [1, 2, 3], 1, forceWriteMetadata: false), Throws.Exception);
    }

    [Test]
    public async Task LogWrittenWithFastersCommitManager_CanBeRecovered_AndViceVersa()
    {
        const string topic = "legacy";
        var serializer = new ProtobufLogEntrySerializer();

        // write log like previous Topos versions did
        long legacyCommittedUntilAddress;

        using (var device = new AzureStorageDevice(ConnectionString, _containerName, topic, "data", underLease: true))
        using (var commitManager = new DeviceLogCommitCheckpointManager(new AzureStorageNamedDeviceFactory(ConnectionString), new DefaultCheckpointNamingScheme($"{_containerName}/{topic}")))
        using (var log = new FasterLog(new FasterLogSettings { LogCommitManager = commitManager, LogDevice = device, PageSizeBits = 23 }))
        {
            log.Enqueue(FasterLogConsumerImplementation.DummyData);
            log.Enqueue(serializer.Serialize(WaitHelper.NewMessage("one")));
            log.Enqueue(serializer.Serialize(WaitHelper.NewMessage("two")));
            await log.CommitAsync();
            legacyCommittedUntilAddress = log.CommittedUntilAddress;
        }

        long newCommittedUntilAddress;

        // open it with the current device manager, write some more, and read everything
        using (var deviceManager = new BlobStorageDeviceManager(_loggerFactory, ConnectionString, _containerName))
        {
            var log = deviceManager.GetLog(topic);
            Assert.That(log.CommittedUntilAddress, Is.EqualTo(legacyCommittedUntilAddress));

            using (var eventExpirationHelper = new EventExpirationHelper(_loggerFactory, deviceManager, serializer, []))
            using (var producer = new FasterLogProducerImplementation(_loggerFactory, deviceManager, serializer, eventExpirationHelper))
            {
                producer.Initialize();
                await producer.SendAsync(topic, "key", WaitHelper.NewMessage("three"));
            }

            var dispatcher = new CollectingDispatcher();

            using (var consumer = new FasterLogConsumerImplementation(_loggerFactory, deviceManager, serializer, [topic], dispatcher, new InMemPositionManager()))
            {
                consumer.Start();
                await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 3, TimeSpan.FromSeconds(10), "3 messages received");
            }

            Assert.That(dispatcher.Messages.Texts(), Is.EqualTo(new[] { "one", "two", "three" }));

            newCommittedUntilAddress = log.CommittedUntilAddress;
        }

        // previous Topos versions can still recover the log
        using (var device = new AzureStorageDevice(ConnectionString, _containerName, topic, "data", underLease: true))
        using (var commitManager = new DeviceLogCommitCheckpointManager(new AzureStorageNamedDeviceFactory(ConnectionString), new DefaultCheckpointNamingScheme($"{_containerName}/{topic}")))
        using (var log = new FasterLog(new FasterLogSettings { LogCommitManager = commitManager, LogDevice = device, PageSizeBits = 23 }))
        {
            Assert.That(log.CommittedUntilAddress, Is.EqualTo(newCommittedUntilAddress));
        }
    }

    [Test]
    public async Task TerminatedStorageDevice_IsFatal_ProducerFails_AndNothingIsCommitted()
    {
        const string topic = "terminated";
        var serializer = new ProtobufLogEntrySerializer();
        var dispatcher = new CollectingDispatcher();
        long committedBeforeTermination;

        using (var deviceManager = new BlobStorageDeviceManager(_loggerFactory, ConnectionString, _containerName))
        {
            var log = deviceManager.GetLog(topic);
            var monitor = LogMonitor.TryGet(log);

            using var eventExpirationHelper = new EventExpirationHelper(_loggerFactory, deviceManager, serializer, []);
            using var producer = new FasterLogProducerImplementation(_loggerFactory, deviceManager, serializer, eventExpirationHelper, commitTimeout: TimeSpan.FromSeconds(3));
            producer.Initialize();

            await producer.SendAsync(topic, "key", WaitHelper.NewMessage("before"));
            committedBeforeTermination = log.CommittedUntilAddress;

            // simulate what FASTER does when it loses its lease, or a storage operation hangs for more than 90 s
            TerminateDevice(topic);

            Assert.That(monitor.IsFatal, Is.True);
            Assert.That(FasterLogHealth.HasFatalProblems, Is.True);
            Console.WriteLine(string.Join(Environment.NewLine, monitor.GetProblems()));

            Assert.ThrowsAsync<FasterLogUnhealthyException>(() => producer.SendAsync(topic, "key", WaitHelper.NewMessage("after")));

            // even when writing directly to the log, the (fake) writes are not committed
            log.Enqueue(serializer.Serialize(WaitHelper.NewMessage("direct")));
            var commit = log.CommitAsync().AsTask();
            await Task.WhenAny(commit, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.That(log.CommittedUntilAddress, Is.EqualTo(committedBeforeTermination));
        }

        // after a restart, the log contains exactly what was confirmed
        using (var deviceManager = new BlobStorageDeviceManager(_loggerFactory, ConnectionString, _containerName))
        {
            var log = deviceManager.GetLog(topic);
            Assert.That(log.CommittedUntilAddress, Is.EqualTo(committedBeforeTermination));

            using var consumer = new FasterLogConsumerImplementation(_loggerFactory, deviceManager, serializer, [topic], dispatcher, new InMemPositionManager());
            consumer.Start();
            await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 1, TimeSpan.FromSeconds(10), "1 message received");
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.That(dispatcher.Messages.Texts(), Is.EqualTo(new[] { "before" }));
        }
    }

    void TerminateDevice(string topic)
    {
        // get the pooled device (same key as the device manager uses)
        var deviceKey = $"Type=Device;ConnectionString={ConnectionString};ContainerName={_containerName};Topic={topic}";

        using var pooled = SingletonPool.GetInstance<AzureStorageDevice>(deviceKey, () => throw new InvalidOperationException("Device should exist already"));

        var errorHandler = FasterInternals.GetStorageErrorHandler(pooled.Instance);
        errorHandler.HandleError("test", "Simulated storage error", null, terminatePartition: true, reportAsWarning: false);
    }

    Topos.Logging.ILogger Logger() => _loggerFactory.GetLogger(typeof(TestAzureStorageHealth));
}
