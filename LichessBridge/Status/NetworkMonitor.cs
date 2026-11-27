using System.Net.NetworkInformation;
using System.Net.Sockets;
using DotNetLab.LichessBridge.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Status;

public sealed class NetworkMonitor(NetworkStatus status, IOptions<LichessOptions> options, TimeProvider timeProvider, Func<string, CancellationToken, Task<PingResult>>? probe = null) : BackgroundService
{
    private readonly Func<string, CancellationToken, Task<PingResult>> sendPing = probe ?? SendPingAsync;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), timeProvider);
        try
        {
            do
            {
                await MeasureAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task MeasureAsync(CancellationToken stoppingToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), timeProvider);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timeout.Token);
        try
        {
            status.RecordPing(await sendPing(options.Value.BaseUri.DnsSafeHost, cancellation.Token));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested is false)
        {
            status.RecordPing(new PingResult(null, "timeout"));
        }
        catch (Exception exception) when (exception is PingException or SocketException or PlatformNotSupportedException or System.Security.SecurityException)
        {
            status.RecordPing(new PingResult(null, "unavailable"));
        }
    }

    private static async Task<PingResult> SendPingAsync(string host, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(2), cancellationToken: cancellationToken);

        return reply.Status is IPStatus.Success ? new PingResult(reply.RoundtripTime, "success") : new PingResult(null, reply.Status.ToString());
    }
}
