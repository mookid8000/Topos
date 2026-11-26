using System;
using System.Collections.Generic;
using Topos.Faster;
// ReSharper disable UnusedMember.Global

namespace Topos.Config;

public class FasterProducerConfigurationBuilder
{
    readonly Dictionary<string, TimeSpan> _maxAges = new();

    TimeSpan _commitTimeout = FasterLogProducerImplementation.DefaultCommitTimeout;

    internal IEnumerable<KeyValuePair<string, TimeSpan>> GetMaxAges() => _maxAges;

    internal TimeSpan GetCommitTimeout() => _commitTimeout;

    /// <summary>
    /// By default, topics are compacted to keep events 7 days back. Call this function to explicitly set the max age for events for the given topic
    /// </summary>
    public FasterProducerConfigurationBuilder SetMaxAge(string topic, TimeSpan maxAge)
    {
        if (topic == null) throw new ArgumentNullException(nameof(topic));

        _maxAges[topic] = maxAge;
        return this;
    }

    /// <summary>
    /// Sets the max time to wait for a batch of messages to be written and committed. When it is exceeded, the send
    /// fails with a <see cref="TimeoutException"/> (the messages may still be persisted later, so the caller should
    /// treat this like any other failed send, i.e. retry, which might result in duplicates). Default is 60 seconds.
    /// </summary>
    public FasterProducerConfigurationBuilder SetCommitTimeout(TimeSpan commitTimeout)
    {
        if (commitTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(commitTimeout), commitTimeout, "Commit timeout must be positive");

        _commitTimeout = commitTimeout;
        return this;
    }
}
