using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Extensions.Logging;

namespace DotNetLab.LichessBridge.Diagnostics;

public sealed class HttpTransportTiming : IDisposable
{
    private static readonly AsyncLocal<HttpTransportTiming?> current = new();
    private static readonly Lazy<TransportEventListener> listener = new(() => new TransportEventListener());
    private readonly HttpTransportTiming? previous = current.Value;
    private readonly Lock sync = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private long requestHeadersSent;
    private long responseHeadersReceived;
    private long dnsStarted;
    private long connectStarted;
    private long tlsStarted;
    private bool disposed;
    public int EventsObserved { get; private set; }
    public double PoolQueueMilliseconds { get; private set; } = double.NaN;
    public int QueueSamples { get; private set; }
    public long? ConnectionId { get; private set; }
    public double DnsMilliseconds { get; private set; } = double.NaN;
    public double ConnectMilliseconds { get; private set; } = double.NaN;
    public double TlsMilliseconds { get; private set; } = double.NaN;
    public double ResponseHeadersMilliseconds => MoveTiming.Milliseconds(started, responseHeadersReceived);
    public double AfterRequestHeadersMilliseconds => MoveTiming.Milliseconds(requestHeadersSent, responseHeadersReceived);

    private HttpTransportTiming()
    {
        _ = listener.Value;
        current.Value = this;
    }

    public static HttpTransportTiming Start() => new();

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
        }

        current.Value = previous;
    }

    public void Log(ILogger logger, MoveTiming move, int attempt, int? statusCode, string? version, double totalMilliseconds)
    {
        lock (sync)
        {
            logger.LogDebug("HttpTransportTiming GameId={GameId} Ply={Ply} CorrelationId={CorrelationId} Attempt={Attempt} StatusCode={StatusCode} HttpVersion={HttpVersion} TotalMs={TotalMs:F3} PoolQueueMs={PoolQueueMs:F3} QueueSamples={QueueSamples} ConnectionId={ConnectionId} DnsMs={DnsMs:F3} ConnectMs={ConnectMs:F3} TlsMs={TlsMs:F3} ResponseHeadersMs={ResponseHeadersMs:F3} AfterRequestHeadersMs={AfterRequestHeadersMs:F3} EventsObserved={EventsObserved}", move.GameId, move.Ply, move.CorrelationId, attempt, statusCode, version, totalMilliseconds, PoolQueueMilliseconds, QueueSamples, ConnectionId, DnsMilliseconds, ConnectMilliseconds, TlsMilliseconds, ResponseHeadersMilliseconds, AfterRequestHeadersMilliseconds, EventsObserved);
        }
    }

    private void Record(EventWrittenEventArgs notification)
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            var timestamp = Stopwatch.GetTimestamp();
            switch (notification.EventSource.Name, notification.EventName)
            {
                case ("System.Net.Http", "RequestStart"):
                    EventsObserved++;
                    break;
                case ("System.Net.Http", "RequestLeftQueue"):
                    EventsObserved++;
                    PoolQueueMilliseconds = (double.IsNaN(PoolQueueMilliseconds) ? 0 : PoolQueueMilliseconds) + Convert.ToDouble(notification.Payload![0]);
                    QueueSamples++;
                    break;
                case ("System.Net.Http", "RequestHeadersStart"):
                    EventsObserved++;
                    ConnectionId = Convert.ToInt64(notification.Payload![0]);
                    PoolQueueMilliseconds = double.IsNaN(PoolQueueMilliseconds) ? 0 : PoolQueueMilliseconds;
                    break;
                case ("System.Net.Http", "RequestHeadersStop"):
                    EventsObserved++;
                    requestHeadersSent = timestamp;
                    break;
                case ("System.Net.Http", "ResponseHeadersStop"):
                    EventsObserved++;
                    responseHeadersReceived = timestamp;
                    break;
                case ("System.Net.NameResolution", "ResolutionStart"):
                    dnsStarted = timestamp;
                    break;
                case ("System.Net.NameResolution", "ResolutionStop"):
                    DnsMilliseconds = MoveTiming.Milliseconds(dnsStarted, timestamp);
                    break;
                case ("System.Net.Sockets", "ConnectStart"):
                    connectStarted = timestamp;
                    break;
                case ("System.Net.Sockets", "ConnectStop"):
                    ConnectMilliseconds = MoveTiming.Milliseconds(connectStarted, timestamp);
                    break;
                case ("System.Net.Security", "HandshakeStart"):
                    tlsStarted = timestamp;
                    break;
                case ("System.Net.Security", "HandshakeStop"):
                    TlsMilliseconds = MoveTiming.Milliseconds(tlsStarted, timestamp);
                    break;
            }
        }
    }

    private sealed class TransportEventListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name is "System.Net.Http" or "System.Net.NameResolution" or "System.Net.Sockets" or "System.Net.Security")
            {
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.None);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) => current.Value?.Record(eventData);
    }
}
