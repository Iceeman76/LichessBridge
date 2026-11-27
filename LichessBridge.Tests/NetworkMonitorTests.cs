using System.Net.NetworkInformation;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace DotNetLab.LichessBridge.Tests;

public sealed class NetworkMonitorTests
{
    [Test]
    public async Task MeasuresConfiguredHostImmediatelyAndEveryFifteenSeconds()
    {
        var time = new FakeTimeProvider();
        var status = new NetworkStatus(time);
        var calls = 0;
        var hostName = string.Empty;
        using var service = new NetworkMonitor(status, Options.Create(new LichessOptions { BaseUri = new Uri("https://chess.example:1234/") }), time, (host, _) =>
        {
            hostName = host;
            Interlocked.Increment(ref calls);

            return Task.FromResult(new PingResult(7, "success"));
        });
        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => status.Ping is not null);
        time.Advance(TimeSpan.FromSeconds(14));
        Assert.That(Volatile.Read(ref calls), Is.EqualTo(1));
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => Volatile.Read(ref calls) is 2);
        time.Advance(TimeSpan.FromSeconds(15));
        await WaitForAsync(() => Volatile.Read(ref calls) is 3);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(hostName, Is.EqualTo("chess.example"));
            Assert.That(status.Ping!.Result.RoundtripMilliseconds, Is.EqualTo(7));
            Assert.That(service.ExecuteTask!.IsCompletedSuccessfully, Is.True);
        });
    }

    [Test]
    public async Task TimesOutProbeAndCancelsOutstandingProbeOnShutdown()
    {
        var time = new FakeTimeProvider();
        var status = new NetworkStatus(time);
        var calls = 0;
        using var service = new NetworkMonitor(status, Options.Create(new LichessOptions()), time, async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return new PingResult(7, "success");
        });
        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => Volatile.Read(ref calls) is 1);
        time.Advance(TimeSpan.FromSeconds(2));
        await WaitForAsync(() => status.Ping?.Result.Status is "timeout");
        time.Advance(TimeSpan.FromSeconds(13));
        await WaitForAsync(() => Volatile.Read(ref calls) is 2);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.That(service.ExecuteTask!.IsCompletedSuccessfully, Is.True);
    }

    [Test]
    public async Task RecoversAfterIcmpFailureInsteadOfStoppingBridge()
    {
        var time = new FakeTimeProvider();
        var status = new NetworkStatus(time);
        var calls = 0;
        using var service = new NetworkMonitor(status, Options.Create(new LichessOptions()), time, (_, _) => Interlocked.Increment(ref calls) is 1 ? throw new PingException("ICMP blocked") : Task.FromResult(new PingResult(8, "success")));
        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => status.Ping?.Result.Status is "unavailable");
        time.Advance(TimeSpan.FromSeconds(15));
        await WaitForAsync(() => status.Ping?.Result.RoundtripMilliseconds is 8);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.That(service.ExecuteTask!.IsCompletedSuccessfully, Is.True);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        while (condition() is false)
        {
            await Task.Delay(10, cancellation.Token);
        }
    }
}
