using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using FASTER.core;
using Topos.Logging;

namespace Topos.Internals;

/// <summary>
/// FasterLog commit manager that stores commit metadata in Azure blobs and - unlike FASTER's own
/// <see cref="DeviceLogCommitCheckpointManager"/> - never pretends that a failed commit succeeded.
/// <para>
/// FASTER's commit manager ignores the error code of its commit metadata writes, so FasterLog updates its
/// committed state in memory (producers see successful commits, consumers read on, and consumer positions are saved),
/// even though nothing was persisted. After a restart, the log is then recovered from an older commit, and the
/// addresses after it are reused. This commit manager throws when a commit cannot be written, which leaves
/// FasterLog's committed state where it was.
/// </para>
/// <para>
/// It uses the same blob names as FASTER's commit manager (<c>{directory}/log-commits/commit.{n}.0</c>) and
/// the same content format (an int32 length followed by the metadata), so it reads commits written by older
/// versions, and older versions can read the commits it writes. New commits are written as block blobs instead of
/// 512 GiB page blobs.
/// </para>
/// </summary>
class AzureBlobLogCommitManager : ILogCommitManager
{
    const string CommitBlobPrefix = "commit.";
    const int SectorSize = 512;
    const int InitialReadLength = 4096;
    const int MaxCommitMetadataLength = 64 * 1024 * 1024;

    readonly BlobContainerClient _containerClient;
    readonly string _commitsPrefix;
    readonly TimeSpan _operationTimeout;
    readonly ILogger _logger;
    readonly object _historyLock = new();

    // the two most recent commits are kept, so recovery can fall back to the previous one if the latest is unreadable
    long _latestCommitNum;
    long _previousCommitNum;

    int _recoveryReadFailures;

    public AzureBlobLogCommitManager(string connectionString, string containerName, string directoryName, ILogger logger, TimeSpan? operationTimeout = null)
    {
        if (connectionString == null) throw new ArgumentNullException(nameof(connectionString));
        if (containerName == null) throw new ArgumentNullException(nameof(containerName));
        if (directoryName == null) throw new ArgumentNullException(nameof(directoryName));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(30);

        var options = new BlobClientOptions();
        options.Retry.Mode = Azure.Core.RetryMode.Exponential;
        options.Retry.MaxRetries = 5;
        options.Retry.Delay = TimeSpan.FromSeconds(0.5);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(5);
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(20);

        _containerClient = new BlobContainerClient(connectionString, containerName, options);
        _commitsPrefix = $"{directoryName}/log-commits/";
    }

    /// <summary>
    /// Number of commits that could not be read because of a storage error during recovery. FASTER silently falls
    /// back to an older commit when a commit cannot be read, which would rewind the log - so the device manager checks
    /// this after recovery and refuses to use the log, if it is not 0.
    /// </summary>
    public int RecoveryReadFailures => _recoveryReadFailures;

    /// <summary>
    /// Invoked before each commit is written - throws when the log must not be committed anymore. This is important,
    /// because after FASTER has terminated the data device, it reports writes as successful even though nothing was
    /// written, and persisting a commit for such writes would make the log point to data that does not exist.
    /// </summary>
    public Action BeforeCommit { get; set; }

    string GetBlobName(long commitNum) => $"{_commitsPrefix}{CommitBlobPrefix}{commitNum}.0";

    public void Commit(long beginAddress, long untilAddress, byte[] commitMetadata, long commitNum, bool forceWriteMetadata)
    {
        var blobName = GetBlobName(commitNum);

        try
        {
            BeforeCommit?.Invoke();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Refusing to write FasterLog commit {commitNum} (until address {untilAddress})", commitNum, untilAddress);
            throw;
        }

        // same format as FASTER's DeviceLogCommitCheckpointManager: int32 length + metadata, padded to sector size
        var length = 4 + commitMetadata.Length;
        var paddedLength = (length + SectorSize - 1) / SectorSize * SectorSize;
        var bytes = new byte[paddedLength];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), commitMetadata.Length);
        commitMetadata.CopyTo(bytes, 4);

        try
        {
            using var cancellationTokenSource = new CancellationTokenSource(_operationTimeout);

            _containerClient.GetBlobClient(blobName)
                .Upload(BinaryData.FromBytes(bytes), overwrite: true, cancellationToken: cancellationTokenSource.Token);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not write FasterLog commit {commitNum} (until address {untilAddress}) to blob {blobName} - the commit is NOT persisted",
                commitNum, untilAddress, blobName);

            // FASTER swallows this exception, but its committed state is not updated, so the commit stalls, and
            // the log monitor will detect it, report it, and retry
            throw;
        }

        long commitToDelete;

        lock (_historyLock)
        {
            commitToDelete = _previousCommitNum;
            _previousCommitNum = _latestCommitNum;
            _latestCommitNum = commitNum;
        }

        if (commitToDelete > 0 && commitToDelete != commitNum)
        {
            _ = Task.Run(() => DeleteCommitAsync(commitToDelete));
        }
    }

    public byte[] GetCommitMetadata(long commitNum)
    {
        var blobName = GetBlobName(commitNum);
        var blobClient = _containerClient.GetBlobClient(blobName);

        byte[] Download(int count)
        {
            using var cancellationTokenSource = new CancellationTokenSource(_operationTimeout);

            // ALWAYS download a range - commit blobs written by FASTER's own commit manager are 512 GiB page blobs
            var options = new BlobDownloadOptions { Range = new HttpRange(0, count) };

            return blobClient.DownloadContent(options, cancellationTokenSource.Token).Value.Content.ToArray();
        }

        byte[] buffer;

        try
        {
            buffer = Download(InitialReadLength);
        }
        catch (Exception exception)
        {
            RegisterReadFailure(exception, commitNum, blobName);
            throw;
        }

        if (buffer.Length < 4)
        {
            _logger.Error("FasterLog commit blob {blobName} is too short ({length} bytes) - skipping it, which means that the log will be recovered from an OLDER commit (if there is one), and data after it will be overwritten", blobName, buffer.Length);
            throw new FormatException($"Commit blob {blobName} contains only {buffer.Length} bytes");
        }

        var length = BitConverter.ToInt32(buffer, 0);

        if (length <= 0 || length > MaxCommitMetadataLength)
        {
            _logger.Error("FasterLog commit blob {blobName} has invalid metadata length {length} - skipping it, which means that the log will be recovered from an OLDER commit (if there is one), and data after it will be overwritten", blobName, length);
            throw new FormatException($"Commit blob {blobName} has invalid metadata length {length}");
        }

        if (buffer.Length < length + 4)
        {
            try
            {
                buffer = Download(length + 4);
            }
            catch (Exception exception)
            {
                RegisterReadFailure(exception, commitNum, blobName);
                throw;
            }
        }

        return buffer.AsSpan(4, length).ToArray();
    }

    void RegisterReadFailure(Exception exception, long commitNum, string blobName)
    {
        // a commit that has disappeared in the meantime is not a storage error
        if (exception is RequestFailedException { Status: 404 }) return;

        Interlocked.Increment(ref _recoveryReadFailures);
        _logger.Error(exception, "Could not read FasterLog commit {commitNum} from blob {blobName}", commitNum, blobName);
    }

    public IEnumerable<long> ListCommits()
    {
        using var cancellationTokenSource = new CancellationTokenSource(_operationTimeout);

        var prefix = _commitsPrefix + CommitBlobPrefix;

        // materialize, so storage errors are thrown here (FASTER does not catch them, so recovery fails loudly)
        return _containerClient.GetBlobs(prefix: prefix, cancellationToken: cancellationTokenSource.Token)
            .Select(blob => TryParseCommitNum(blob.Name.Substring(_commitsPrefix.Length)))
            .Where(commitNum => commitNum != null)
            .Select(commitNum => commitNum.Value)
            .Distinct()
            .OrderByDescending(commitNum => commitNum)
            .ToList();
    }

    static long? TryParseCommitNum(string fileName)
    {
        // "commit.<n>.0"
        var parts = fileName.Split('.');
        if (parts.Length != 3) return null;
        return long.TryParse(parts[1], out var commitNum) ? commitNum : null;
    }

    public void RemoveCommit(long commitNum) => DeleteCommitAsync(commitNum).GetAwaiter().GetResult();

    public void RemoveAllCommits()
    {
        foreach (var commitNum in ListCommits())
        {
            RemoveCommit(commitNum);
        }
    }

    public void OnRecovery(long commitNum)
    {
        lock (_historyLock)
        {
            _latestCommitNum = commitNum;
            _previousCommitNum = 0;
        }

        _logger.Info("FasterLog recovered from commit {commitNum}", commitNum);

        // like FASTER's commit manager: remove all other commits
        try
        {
            foreach (var other in ListCommits().Where(n => n != commitNum))
            {
                RemoveCommit(other);
            }
        }
        catch (Exception exception)
        {
            _logger.Warn(exception, "Could not remove old FasterLog commits after recovering from commit {commitNum}", commitNum);
        }
    }

    async Task DeleteCommitAsync(long commitNum)
    {
        var blobName = GetBlobName(commitNum);

        try
        {
            using var cancellationTokenSource = new CancellationTokenSource(_operationTimeout);

            await _containerClient.GetBlobClient(blobName).DeleteIfExistsAsync(cancellationToken: cancellationTokenSource.Token);
        }
        catch (Exception exception)
        {
            // not critical - an old commit lying around is harmless (recovery uses the newest readable one)
            _logger.Warn(exception, "Could not delete old FasterLog commit blob {blobName}", blobName);
        }
    }

    public void Dispose()
    {
    }
}
