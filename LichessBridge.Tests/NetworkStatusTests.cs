using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Time.Testing;

namespace DotNetLab.LichessBridge.Tests;

public sealed class NetworkStatusTests
{
    [Test]
    public void ShowsIndependentPingAndHttpAgesAndPreservesMeasurementsBetweenUpdates()
    {
        var time = new FakeTimeProvider();
        var status = new NetworkStatus(time);
        status.RecordPing(new PingResult(7, "success"));
        time.Advance(TimeSpan.FromSeconds(10));
        status.RecordHttp(133, 0, 200);
        time.Advance(TimeSpan.FromSeconds(1));
        status.RecordClockCost(50);
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.That(status.GetDisplayText(), Is.EqualTo("Ping: 7 ms (12s ago) | Clock cost: 50 ms (1s ago) | Move HTTP: 133 ms | Pool: 0 ms (2s ago)"));
    }

    [Test]
    public void ReplacesSuccessfulPingWithFailureAndDistinguishesMissingQueueMeasurement()
    {
        var status = new NetworkStatus(new FakeTimeProvider());
        status.RecordPing(new PingResult(7, "success"));
        status.RecordPing(new PingResult(null, "timeout"));
        status.RecordHttp(150, double.NaN, null);

        Assert.That(status.GetDisplayText(), Is.EqualTo("Ping: timeout (0s ago) | Clock cost: waiting for update | Move HTTP: 150 ms (failed) | Pool: unavailable (0s ago)"));
    }

    [Test]
    public void ShowsWaitingStateAndHttpFailuresWithoutTreatingThemAsNetworkPingFailures()
    {
        var time = new FakeTimeProvider();
        var status = new NetworkStatus(time);
        Assert.That(status.GetDisplayText(), Is.EqualTo("Ping: measuring... | Clock cost: waiting for update | Move HTTP: waiting for move"));
        status.RecordPing(new PingResult(7, "success"));
        status.RecordHttp(123, 4, 429);
        time.Advance(TimeSpan.FromSeconds(75));

        Assert.That(status.GetDisplayText(), Is.EqualTo("Ping: 7 ms (1m 15s ago) | Clock cost: waiting for update | Move HTTP: 123 ms (HTTP 429) | Pool: 4 ms (1m 15s ago)"));
    }

    [TestCase(50L, "50 ms")]
    [TestCase(-100L, "-100 ms")]
    [TestCase(null, "unavailable")]
    public void ReplacesPreviousClockCostWithoutClampingOrInventingMissingMeasurements(long? milliseconds, string expected)
    {
        var status = new NetworkStatus(new FakeTimeProvider());
        status.RecordClockCost(123);
        status.RecordClockCost(milliseconds);

        Assert.Multiple(() =>
        {
            Assert.That(status.ClockCost!.Milliseconds, Is.EqualTo(milliseconds));
            Assert.That(status.GetDisplayText(), Does.Contain($"Clock cost: {expected} (0s ago)"));
        });
    }
}
