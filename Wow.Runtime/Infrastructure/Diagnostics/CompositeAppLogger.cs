using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Diagnostics;

public sealed class CompositeAppLogger : IAppLogger
{
    private readonly IReadOnlyList<IAppLogger> _loggers;

    public CompositeAppLogger(params IAppLogger[] loggers)
    {
        _loggers = loggers.Where(logger => logger is not null).ToArray();
    }

    public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        foreach (var logger in _loggers)
        {
            logger.Info(eventName, fields);
        }
    }

    public void Warn(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
        foreach (var logger in _loggers)
        {
            logger.Warn(eventName, fields);
        }
    }

    public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
        foreach (var logger in _loggers)
        {
            logger.Error(eventName, exception, fields);
        }
    }
}
