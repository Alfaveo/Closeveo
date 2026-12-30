namespace Closeveo;

public sealed class FetchAttempt
{
    public bool Success;

    public bool RetryLater;
    public string Message = "";

    public static FetchAttempt Ok(string message) => new FetchAttempt { Success = true, Message = message ?? "" };
    public static FetchAttempt Retry(string message) => new FetchAttempt { RetryLater = true, Message = message ?? "" };
    public static FetchAttempt Fail(string message) => new FetchAttempt { Message = message ?? "" };
}
