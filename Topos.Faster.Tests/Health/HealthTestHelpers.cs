using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FASTER.core;
using Topos.Consumer;
using Topos.Serialization;

namespace Topos.Faster.Tests.Health;

class CollectingDispatcher : IConsumerDispatcher
{
    public ConcurrentQueue<ReceivedTransportMessage> Messages { get; } = new();

    public void Dispatch(ReceivedTransportMessage transportMessage) => Messages.Enqueue(transportMessage);

    public Task RevokeAsync(string topic, IEnumerable<int> partitions) => Task.CompletedTask;
}

class InMemPositionManager : IPositionManager
{
    readonly ConcurrentDictionary<string, Position> _positions = new();

    public Task SetAsync(Position position)
    {
        _positions[$"{position.Topic}/{position.Partition}"] = position;
        return Task.CompletedTask;
    }

    public Task<Position> GetAsync(string topic, int partition) =>
        Task.FromResult(_positions.TryGetValue($"{topic}/{partition}", out var position) ? position : null);
}

/// <summary>
/// Device manager that returns one single, preconfigured log
/// </summary>
class SingleLogDeviceManager(FasterLog log) : IDeviceManager
{
    public FasterLog GetLog(string topic) => log;
}

/// <summary>
/// Commit manager decorator that can make commits block or fail
/// </summary>
class ControllableCommitManager(ILogCommitManager inner) : ILogCommitManager
{
    readonly ManualResetEventSlim _gate = new(initialState: true);

    int _failuresLeft;
    int _commitCalls;

    public int CommitCalls => _commitCalls;

    public void Block() => _gate.Reset();

    public void Unblock() => _gate.Set();

    public void FailNext(int count) => _failuresLeft = count;

    public void Commit(long beginAddress, long untilAddress, byte[] commitMetadata, long commitNum, bool forceWriteMetadata)
    {
        Interlocked.Increment(ref _commitCalls);

        _gate.Wait();

        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new InvalidOperationException("Simulated commit failure");
        }

        inner.Commit(beginAddress, untilAddress, commitMetadata, commitNum, forceWriteMetadata);
    }

    public void Dispose()
    {
        _gate.Set();
        inner.Dispose();
    }

    public byte[] GetCommitMetadata(long commitNum) => inner.GetCommitMetadata(commitNum);
    public IEnumerable<long> ListCommits() => inner.ListCommits();
    public void RemoveCommit(long commitNum) => inner.RemoveCommit(commitNum);
    public void RemoveAllCommits() => inner.RemoveAllCommits();
    public void OnRecovery(long commitNum) => inner.OnRecovery(commitNum);
}

static class WaitHelper
{
    public static async Task WaitUntil(Func<bool> condition, TimeSpan timeout, string description)
    {
        var stopwatch = Stopwatch.StartNew();

        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
            {
                throw new TimeoutException($"Condition '{description}' was not met within {timeout}");
            }

            await Task.Delay(50);
        }
    }

    public static TransportMessage NewMessage(string text) =>
        new(new Dictionary<string, string> { ["text"] = text }, System.Text.Encoding.UTF8.GetBytes(text));

    public static IEnumerable<string> Texts(this IEnumerable<ReceivedTransportMessage> messages) => messages.Select(m => m.Headers["text"]);
}
