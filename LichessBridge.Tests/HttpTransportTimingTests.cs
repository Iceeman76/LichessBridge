using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Diagnostics;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Lichess;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Tests;

public sealed class HttpTransportTimingTests
{
    [Test]
    public async Task DoesNotReportZeroTransportDelayWhenHandlerProvidesNoTransportEvents()
    {
        using var client = new HttpClient(new InMemoryHandler());
        var timing = await SendAsync(client, new Uri("http://test.invalid/"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(timing.ConnectionId, Is.Null);
            Assert.That(timing.PoolQueueMilliseconds, Is.NaN);
            Assert.That(timing.ResponseHeadersMilliseconds, Is.NaN);
        });
    }

    [Test]
    public async Task SeparatesConnectionPoolQueueFromResponseWaitAndReusesConnection()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1, UseProxy = false };
        using var client = new HttpClient(handler);
        var first = SendAsync(client, address, cancellation.Token);
        using var connection = await server.AcceptTcpClientAsync(cancellation.Token);
        await ReadHeadersAsync(connection.GetStream(), cancellation.Token);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = SendAsync(client, address, cancellation.Token, queued);
        await queued.Task;
        await Task.Delay(100, cancellation.Token);
        await RespondAsync(connection.GetStream(), cancellation.Token);
        var firstTiming = await first;
        await ReadHeadersAsync(connection.GetStream(), cancellation.Token);
        await RespondAsync(connection.GetStream(), cancellation.Token);
        var secondTiming = await second;

        Assert.Multiple(() =>
        {
            Assert.That(firstTiming.EventsObserved, Is.GreaterThan(0));
            Assert.That(firstTiming.ConnectionId, Is.Not.Null);
            Assert.That(secondTiming.ConnectionId, Is.EqualTo(firstTiming.ConnectionId));
            Assert.That(secondTiming.PoolQueueMilliseconds, Is.GreaterThanOrEqualTo(80));
            Assert.That(firstTiming.PoolQueueMilliseconds, Is.LessThan(secondTiming.PoolQueueMilliseconds));
            Assert.That(secondTiming.QueueSamples, Is.GreaterThan(0));
            Assert.That(secondTiming.AfterRequestHeadersMilliseconds, Is.LessThan(secondTiming.PoolQueueMilliseconds));
            Assert.That(firstTiming.AfterRequestHeadersMilliseconds, Is.GreaterThanOrEqualTo(80));
        });
    }

    [Test]
    public async Task DistinguishesDelayedResponseHeadersFromDelayedBody()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler);
        var headersReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Stopwatch.GetTimestamp();
        var sending = SendAsync(client, address, cancellation.Token, headersReceived: headersReceived);
        using var connection = await server.AcceptTcpClientAsync(cancellation.Token);
        await ReadHeadersAsync(connection.GetStream(), cancellation.Token);
        await Task.Delay(100, cancellation.Token);
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n"), cancellation.Token);
        await headersReceived.Task;
        await Task.Delay(100, cancellation.Token);
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes("{}"), cancellation.Token);
        var timing = await sending;
        var elapsedMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        Assert.Multiple(() =>
        {
            Assert.That(timing.AfterRequestHeadersMilliseconds, Is.GreaterThanOrEqualTo(80));
            Assert.That(timing.ResponseHeadersMilliseconds, Is.GreaterThanOrEqualTo(timing.AfterRequestHeadersMilliseconds));
            Assert.That(timing.PoolQueueMilliseconds, Is.LessThan(timing.ResponseHeadersMilliseconds));
            Assert.That(elapsedMilliseconds - timing.ResponseHeadersMilliseconds, Is.GreaterThanOrEqualTo(80));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RecordsRealMoveRequestWithOrWithoutDebugLogging(bool debugLogging)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/");
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var http = new HttpClient(handler);
        var logger = new TransportLogger(debugLogging);
        var network = new NetworkStatus(TimeProvider.System);
        var client = new LichessClient(http, Options.Create(new LichessOptions { BaseUri = address, Token = "private-test-token" }), logger, networkStatus: network);
        using var timing = new MoveTiming("local-http", 17, Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow);
        timing.Activate();
        var sending = client.PlayMoveAsync("local-http", new ChessMove("e2e4"), cancellation.Token);
        using var connection = await server.AcceptTcpClientAsync(cancellation.Token);
        await ReadHeadersAsync(connection.GetStream(), cancellation.Token);
        await RespondAsync(connection.GetStream(), cancellation.Token);
        await sending;

        Assert.Multiple(() =>
        {
            Assert.That(network.Http!.Milliseconds, Is.EqualTo(timing.HttpMilliseconds));
            Assert.That(network.Http.PoolQueueMilliseconds, Is.GreaterThanOrEqualTo(0));
            Assert.That(network.Http.StatusCode, Is.EqualTo(200));
        });

        if (debugLogging is false)
        {
            Assert.That(logger.Entries, Is.Empty);

            return;
        }

        var summary = logger.Entries.Single(entry => entry.ContainsKey("PoolQueueMs"));

        Assert.Multiple(() =>
        {
            Assert.That(summary["GameId"], Is.EqualTo("local-http"));
            Assert.That(summary["Ply"], Is.EqualTo(17));
            Assert.That(summary["CorrelationId"], Is.EqualTo(timing.CorrelationId));
            Assert.That(summary["Attempt"], Is.EqualTo(1));
            Assert.That(summary["StatusCode"], Is.EqualTo(200));
            Assert.That(summary["HttpVersion"], Is.EqualTo("1.1"));
            Assert.That(summary["EventsObserved"], Is.GreaterThan(0));
            Assert.That(summary["PoolQueueMs"], Is.GreaterThanOrEqualTo(0));
            Assert.That(summary["ResponseHeadersMs"], Is.GreaterThanOrEqualTo(0));
            Assert.That(summary["TotalMs"], Is.EqualTo(timing.HttpMilliseconds));
            Assert.That(string.Join(";", logger.Entries.SelectMany(entry => entry.Values)), Does.Not.Contain("private-test-token"));
        });
    }

    private static async Task<HttpTransportTiming> SendAsync(HttpClient client, Uri address, CancellationToken cancellationToken, TaskCompletionSource? queued = null, TaskCompletionSource? headersReceived = null)
    {
        using var timing = HttpTransportTiming.Start();
        var sending = client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        queued?.SetResult();
        using var response = await sending;
        headersReceived?.SetResult();
        await response.Content.ReadAsStringAsync(cancellationToken);

        return timing;
    }

    private static async Task ReadHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var received = new StringBuilder();
        var buffer = new byte[1];

        while (received.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) is false)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);

            if (count is 0)
            {
                throw new IOException("Connection closed before request headers were received.");
            }

            received.Append((char)buffer[0]);
        }
    }

    private static async Task RespondAsync(NetworkStream stream, CancellationToken cancellationToken) => await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}"), cancellationToken);

    private sealed class TransportLogger(bool enabled = true) : ILogger<LichessClient>
    {
        public List<Dictionary<string, object?>> Entries { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => enabled;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (enabled is false)
            {
                return;
            }

            Entries.Add(((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary());
        }
    }

    private sealed class InMemoryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}
