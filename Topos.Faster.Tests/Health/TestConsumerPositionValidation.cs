using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Testy;
using Topos.Consumer;
using Topos.Internals;
using Topos.Logging.Console;

namespace Topos.Faster.Tests.Health;

[TestFixture]
public class TestConsumerPositionValidation : FixtureBase
{
    const string Topic = "topic";

    readonly ConsoleLoggerFactory _loggerFactory = new(LogLevel.Debug);

    FileSystemDeviceManager _deviceManager;

    protected override void SetUp()
    {
        base.SetUp();

        _deviceManager = Using(new FileSystemDeviceManager(_loggerFactory, NewTempDirectory()));
    }

    [Test]
    public async Task ConsumesEverything_DefaultPosition()
    {
        await Produce("a", "b", "c");

        var dispatcher = StartConsumer(new InMemPositionManager());

        await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 3, TimeSpan.FromSeconds(10), "3 messages received");

        Assert.That(dispatcher.Messages.Texts(), Is.EqualTo(new[] { "a", "b", "c" }));
    }

    [Test]
    public async Task ResumesFromValidPosition()
    {
        await Produce("a", "b", "c");
        var boundaries = await GetRecordBoundaries(expectedCount: 3);

        var positionManager = new InMemPositionManager();
        await positionManager.SetAsync(new Position(Topic, 0, boundaries[0]));

        var dispatcher = StartConsumer(positionManager);

        await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 2, TimeSpan.FromSeconds(10), "2 messages received");

        Assert.That(dispatcher.Messages.Texts(), Is.EqualTo(new[] { "b", "c" }));
        Assert.That(FasterLogHealth.GetProblems().Where(p => p.LogName.EndsWith(Topic) && p.Component.StartsWith("consumer")), Is.Empty);
    }

    [Test]
    public async Task RejectsPositionInTheMiddleOfARecord()
    {
        await Produce("a", "b", "c");
        var boundaries = await GetRecordBoundaries(expectedCount: 3);

        var positionManager = new InMemPositionManager();
        await positionManager.SetAsync(new Position(Topic, 0, boundaries[0] + 8));

        var dispatcher = StartConsumer(positionManager);
        var monitor = LogMonitor.TryGet(_deviceManager.GetLog(Topic));

        await WaitHelper.WaitUntil(() => monitor.GetProblems().Any(p => p.Component.StartsWith("consumer")), TimeSpan.FromSeconds(10), "consumer problem reported");

        Console.WriteLine(string.Join(Environment.NewLine, monitor.GetProblems()));

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.That(dispatcher.Messages, Is.Empty);

        // correcting the position makes the consumer go on
        await positionManager.SetAsync(new Position(Topic, 0, boundaries[1]));

        await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 1, TimeSpan.FromSeconds(10), "1 message received");
        Assert.That(dispatcher.Messages.Texts(), Is.EqualTo(new[] { "c" }));
        Assert.That(monitor.GetProblems().Where(p => p.Component.StartsWith("consumer")), Is.Empty);
    }

    [Test]
    public async Task RejectsPositionBeyondTheEndOfTheLog_EvenWhenTheLogGrowsPastIt()
    {
        await Produce("a", "b", "c");

        var log = _deviceManager.GetLog(Topic);
        var monitor = LogMonitor.TryGet(log);
        var positionBeyondTail = log.CommittedUntilAddress + 100;

        var positionManager = new InMemPositionManager();
        await positionManager.SetAsync(new Position(Topic, 0, positionBeyondTail));

        var dispatcher = StartConsumer(positionManager);

        await WaitHelper.WaitUntil(() => monitor.GetProblems().Any(p => p.Component.StartsWith("consumer")), TimeSpan.FromSeconds(10), "consumer problem reported");

        Console.WriteLine(string.Join(Environment.NewLine, monitor.GetProblems()));

        // now the log grows past the position - the position now points into a record that was written AFTER it was stored
        await Produce(Enumerable.Range(0, 20).Select(n => $"message {n} with a bit of text to take up some space").ToArray());
        Assert.That(log.CommittedUntilAddress, Is.GreaterThan(positionBeyondTail));

        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.That(dispatcher.Messages, Is.Empty, "The consumer must not consume from a position that was rejected");
        Assert.That(monitor.GetProblems().Any(p => p.Component.StartsWith("consumer")), Is.True);
        Assert.That(FasterLogHealth.IsHealthy, Is.False);
    }

    [Test]
    public async Task PositionBeforeBeginningOfLog_ResumesFromBeginning()
    {
        await Produce("a", "b");

        var positionManager = new InMemPositionManager();
        await positionManager.SetAsync(new Position(Topic, 0, 1));

        var dispatcher = StartConsumer(positionManager);

        await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == 2, TimeSpan.FromSeconds(10), "2 messages received");
    }

    async Task<List<long>> GetRecordBoundaries(int expectedCount)
    {
        // the position of a received message is the address of the next record
        var dispatcher = new CollectingDispatcher();

        using var consumer = new FasterLogConsumerImplementation(_loggerFactory, _deviceManager, new ProtobufLogEntrySerializer(), [Topic], dispatcher, new InMemPositionManager());
        consumer.Start();

        await WaitHelper.WaitUntil(() => dispatcher.Messages.Count == expectedCount, TimeSpan.FromSeconds(10), $"{expectedCount} messages received");

        return dispatcher.Messages.Select(m => m.Position.Offset).ToList();
    }

    CollectingDispatcher StartConsumer(IPositionManager positionManager)
    {
        var dispatcher = new CollectingDispatcher();

        var consumer = Using(new FasterLogConsumerImplementation(_loggerFactory, _deviceManager, new ProtobufLogEntrySerializer(), [Topic], dispatcher, positionManager)
        {
            WaitTimeout = TimeSpan.FromSeconds(0.5),
            InvalidPositionRecheckInterval = TimeSpan.FromSeconds(0.5),
        });

        consumer.Start();

        return dispatcher;
    }

    async Task Produce(params string[] texts)
    {
        var serializer = new ProtobufLogEntrySerializer();

        using var eventExpirationHelper = new EventExpirationHelper(_loggerFactory, _deviceManager, serializer, []);
        using var producer = new FasterLogProducerImplementation(_loggerFactory, _deviceManager, serializer, eventExpirationHelper);

        producer.Initialize();

        foreach (var text in texts)
        {
            await producer.SendAsync(Topic, "key", WaitHelper.NewMessage(text));
        }
    }
}
