using System.Net;

namespace DotNetLab.LichessBridge.Lichess;

public sealed class LichessRateLimitException(DateTimeOffset retryAt, bool isServerResponse = false) : HttpRequestException($"Lichess API calls are paused until {retryAt:O}.", null, HttpStatusCode.TooManyRequests)
{
    public DateTimeOffset RetryAt { get; } = retryAt;
    public bool IsServerResponse { get; } = isServerResponse;
}
