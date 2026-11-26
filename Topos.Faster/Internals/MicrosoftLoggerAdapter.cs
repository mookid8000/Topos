using System;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace Topos.Internals;

/// <summary>
/// Forwards FASTER's log output to Topos' logger. FASTER's messages are passed as an argument (not as the message
/// template, because they can contain braces), and exceptions are passed on.
/// </summary>
class MicrosoftLoggerAdapter : ILogger
{
    const string Template = "FASTER {message}";

    readonly Logging.ILogger _logger;

    public MicrosoftLoggerAdapter(Logging.ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
    {
        var message = formatter(state, exception);

        switch (logLevel)
        {
            case LogLevel.None:
            case LogLevel.Trace:
            case LogLevel.Debug:
                _logger.Debug(Template, message);
                break;

            case LogLevel.Information:
                _logger.Info(Template, message);
                break;

            case LogLevel.Warning:
                if (exception != null)
                {
                    _logger.Warn(exception, Template, message);
                }
                else
                {
                    _logger.Warn(Template, message);
                }
                break;

            case LogLevel.Error:
            case LogLevel.Critical:
                if (exception != null)
                {
                    _logger.Error(exception, Template, message);
                }
                else
                {
                    _logger.Error(Template, message);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(logLevel), logLevel, null);
        }
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable BeginScope<TState>(TState state) => null;
}
