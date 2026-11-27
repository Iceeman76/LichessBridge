using System.Globalization;

namespace DotNetLab.LichessBridge.Status;

public sealed class NetworkStatus(TimeProvider timeProvider)
{
    private PingMeasurement? ping;
    private HttpMeasurement? http;
    private ClockCostMeasurement? clockCost;
    public PingMeasurement? Ping => Volatile.Read(ref ping);
    public HttpMeasurement? Http => Volatile.Read(ref http);
    public ClockCostMeasurement? ClockCost => Volatile.Read(ref clockCost);

    public void RecordPing(PingResult result) => Volatile.Write(ref ping, new PingMeasurement(result, timeProvider.GetUtcNow()));
    public void RecordHttp(double milliseconds, double poolQueueMilliseconds, int? statusCode) => Volatile.Write(ref http, new HttpMeasurement(milliseconds, poolQueueMilliseconds, statusCode, timeProvider.GetUtcNow()));
    public void RecordClockCost(long? milliseconds) => Volatile.Write(ref clockCost, new ClockCostMeasurement(milliseconds, timeProvider.GetUtcNow()));

    public string GetDisplayText()
    {
        var currentPing = Ping;
        var currentHttp = Http;
        var currentClockCost = ClockCost;
        var now = timeProvider.GetUtcNow();
        var pingText = currentPing is null ? "Ping: measuring..." : $"Ping: {FormatPing(currentPing.Result)} ({Age(currentPing.MeasuredAt, now)} ago)";
        var clockText = currentClockCost is null ? "Clock cost: waiting for update" : $"Clock cost: {FormatClockCost(currentClockCost.Milliseconds)} ({Age(currentClockCost.MeasuredAt, now)} ago)";
        var httpText = currentHttp is null ? "Move HTTP: waiting for move" : $"Move HTTP: {Milliseconds(currentHttp.Milliseconds)}{FormatHttpStatus(currentHttp.StatusCode)} | Pool: {Milliseconds(currentHttp.PoolQueueMilliseconds)} ({Age(currentHttp.MeasuredAt, now)} ago)";

        return $"{pingText} | {clockText} | {httpText}";
    }

    private static string FormatPing(PingResult result) => result.RoundtripMilliseconds is { } milliseconds ? $"{milliseconds} ms" : result.Status;
    private static string FormatClockCost(long? value) => value is { } milliseconds ? $"{milliseconds.ToString(CultureInfo.InvariantCulture)} ms" : "unavailable";
    private static string Milliseconds(double value) => double.IsNaN(value) ? "unavailable" : $"{value.ToString("0", CultureInfo.InvariantCulture)} ms";
    private static string FormatHttpStatus(int? statusCode) => statusCode is >= 200 and < 300 ? string.Empty : statusCode is null ? " (failed)" : $" (HTTP {statusCode})";

    private static string Age(DateTimeOffset measuredAt, DateTimeOffset now)
    {
        var seconds = Math.Max(0, (long)(now - measuredAt).TotalSeconds);

        return seconds < 60 ? $"{seconds}s" : $"{seconds / 60}m {seconds % 60}s";
    }
}

public sealed record PingResult(long? RoundtripMilliseconds, string Status);
public sealed record PingMeasurement(PingResult Result, DateTimeOffset MeasuredAt);
public sealed record HttpMeasurement(double Milliseconds, double PoolQueueMilliseconds, int? StatusCode, DateTimeOffset MeasuredAt);
public sealed record ClockCostMeasurement(long? Milliseconds, DateTimeOffset MeasuredAt);
