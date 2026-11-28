namespace Roadhog.Core.Common;

public sealed class OperationResult
{
    private OperationResult(bool success, string? error)
    {
        Success = success;
        Error = error;
    }

    public bool Success { get; }

    public string? Error { get; }

    public static OperationResult Ok()
    {
        return new OperationResult(true, null);
    }

    public static OperationResult Fail(string error)
    {
        return new OperationResult(false, string.IsNullOrWhiteSpace(error) ? "Operation failed." : error);
    }
}

public sealed class OperationResult<T>
{
    private OperationResult(bool success, T? value, string? error, long publicationVersion = 0)
    {
        Success = success;
        Value = value;
        Error = error;
        PublicationVersion = publicationVersion;
    }

    public bool Success { get; }

    public T? Value { get; }

    public string? Error { get; }

    // Internal data-provider metadata keeps a value and its actual version together.
    internal long PublicationVersion { get; }

    internal static OperationResult<T> FromPublication(T value, long version) => new(true, value, null, version);

    public static OperationResult<T> Ok(T value)
    {
        return new OperationResult<T>(true, value, null);
    }

    public static OperationResult<T> Fail(string error)
    {
        return new OperationResult<T>(false, default, string.IsNullOrWhiteSpace(error) ? "Operation failed." : error);
    }
}
