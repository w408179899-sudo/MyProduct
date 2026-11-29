namespace Wow.Core.Diagnostics;

public sealed class NoOpAppLogger : IAppLogger
{
    public static NoOpAppLogger Instance { get; } = new();

    private NoOpAppLogger()
    {
    }

    public void Info(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
    }

    public void Warn(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
    {
    }

    public void Error(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
    {
    }
}
