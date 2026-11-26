using System;
using System.Collections.Generic;
using System.Linq;
using Topos.Internals;

namespace Topos.Faster;

/// <summary>
/// Process-wide health status of all FasterLog logs used by Topos in this process (logs are kept in a process-wide
/// singleton pool, so their health is process-wide too).
/// Use this from a health check (e.g. Kubernetes liveness probe), or subscribe to <see cref="ProblemDetected"/>
/// and stop the process when a fatal problem is detected. A log with a fatal problem can NOT recover in-process:
/// the process must be restarted.
/// </summary>
public static class FasterLogHealth
{
    /// <summary>
    /// Raised (on a thread pool thread) whenever a new problem is detected. Handlers must not throw.
    /// </summary>
    public static event Action<FasterLogProblem> ProblemDetected;

    /// <summary>
    /// Gets whether all logs are healthy, i.e. whether there are no current problems at all
    /// </summary>
    public static bool IsHealthy => !GetProblems().Any();

    /// <summary>
    /// Gets whether any log has a fatal problem, which means that the process must be restarted
    /// </summary>
    public static bool HasFatalProblems => GetProblems().Any(p => p.IsFatal);

    /// <summary>
    /// Gets all current problems across all logs
    /// </summary>
    public static IReadOnlyList<FasterLogProblem> GetProblems() => LogMonitor.All.SelectMany(m => m.GetProblems()).ToList();

    internal static void RaiseProblemDetected(FasterLogProblem problem, Topos.Logging.ILogger logger)
    {
        var handler = ProblemDetected;
        if (handler == null) return;

        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                handler(problem);
            }
            catch (Exception exception)
            {
                logger.Error(exception, "Unhandled exception in FasterLogHealth.ProblemDetected handler");
            }
        });
    }
}

/// <summary>
/// Describes a problem with a FasterLog log
/// </summary>
public sealed class FasterLogProblem
{
    internal FasterLogProblem(string logName, string component, string description, bool isFatal, Exception exception, DateTimeOffset detectedAt)
    {
        LogName = logName;
        Component = component;
        Description = description;
        IsFatal = isFatal;
        Exception = exception;
        DetectedAt = detectedAt;
    }

    /// <summary>
    /// Name of the log (e.g. "container/topic" or "directory/topic" - never contains credentials)
    /// </summary>
    public string LogName { get; }

    /// <summary>
    /// The part that detected the problem, e.g. "commit", "storage-device", or "consumer"
    /// </summary>
    public string Component { get; }

    /// <summary>
    /// Human-readable description
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Fatal problems cannot be recovered from in-process - the process must be restarted
    /// </summary>
    public bool IsFatal { get; }

    /// <summary>
    /// Exception that caused the problem, if any
    /// </summary>
    public Exception Exception { get; }

    /// <summary>
    /// When the problem was first detected
    /// </summary>
    public DateTimeOffset DetectedAt { get; }

    /// <inheritdoc />
    public override string ToString() => $"{(IsFatal ? "FATAL " : "")}{LogName}/{Component}: {Description} (since {DetectedAt:O})";
}

/// <summary>
/// Exception thrown when attempting to use a FasterLog log that has a fatal problem
/// </summary>
public class FasterLogUnhealthyException : Exception
{
    /// <summary>
    /// Creates the exception
    /// </summary>
    public FasterLogUnhealthyException(string message, Exception innerException = null) : base(message, innerException)
    {
    }
}
