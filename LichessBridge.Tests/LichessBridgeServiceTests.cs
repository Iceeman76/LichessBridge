using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Engine;
using DotNetLab.LichessBridge.Game;
using DotNetLab.LichessBridge.Lichess;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace DotNetLab.LichessBridge.Tests;

public sealed class LichessBridgeServiceTests
{
    [Test]
    public async Task AcceptsAndStartsNextGameWhileRatingRefreshIsPending()
    {
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshFinished = new TaskCompletionSource<LichessAccount>(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountRequests = 0;
        var account = new LichessAccount("alarm-bot", "AlarmBot");
        var lichess = new ServiceLichessClient([new GameStartEvent("first")])
        {
            AccountRequest = cancellationToken =>
            {
                if (Interlocked.Increment(ref accountRequests) is 1)
                {
                    return Task.FromResult(account);
                }

                refreshStarted.TrySetResult();

                return refreshFinished.Task.WaitAsync(cancellationToken);
            }
        };
        var games = new RecordingGameController();
        using var service = CreateService(lichess, games);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await lichess.AdditionalEvents.Writer.WriteAsync(new ChallengeEvent(new LichessChallenge("incoming", "Benny", false, "standard", "blitz")));
            await lichess.AdditionalEvents.Writer.WriteAsync(new GameStartEvent("second"));
            await games.SecondGameStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(lichess.Accepted, Is.EqualTo(["incoming"]));
                Assert.That(lichess.Declined, Is.Empty);
                Assert.That(games.GameIds, Is.EqualTo(["first", "second"]));
                Assert.That(accountRequests, Is.EqualTo(2));
                Assert.That(refreshFinished.Task.IsCompleted, Is.False);
            });
        }
        finally
        {
            await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task ChallengeNotFoundOrRateLimitDoesNotReconnectStreamOrLeaveBotBusy(bool decline, bool rateLimited)
    {
        var lichess = new ServiceLichessClient([
            new ChallengeEvent(new LichessChallenge("unavailable", "First", decline, "standard", "blitz")),
            new ChallengeEvent(new LichessChallenge("available", "Second", false, "standard", "blitz"))
        ]);
        lichess.ResponseExceptions["unavailable"] = rateLimited ? new LichessRateLimitException(DateTimeOffset.UtcNow.AddMinutes(1)) : new HttpRequestException("Challenge not found", null, System.Net.HttpStatusCode.NotFound);
        using var service = CreateService(lichess, new RecordingGameController());

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(lichess.StreamConnections, Is.EqualTo(1));
                Assert.That(lichess.Accepted, Does.Contain("available"));
                Assert.That(lichess.Declined.Select(challenge => challenge.Id), Does.Not.Contain("available"));
            });
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task AutomaticRateLimitReleasesBusyStateAndDelaysNextAttemptWithoutRecordingOpponentRejection()
    {
        var timeProvider = new FakeTimeProvider();
        var controller = new AutoChallengeController(true);
        var statusDisplay = new RecordingStatusDisplay();
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("opponent", "OpponentBot")],
            ChallengeException = new LichessRateLimitException(timeProvider.GetUtcNow().AddSeconds(62))
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        using var service = CreateService(lichess, new RecordingGameController(), options, statusDisplay, timeProvider, controller);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
            controller.RequestChallenge();
            await statusDisplay.RateLimitCountdownShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
            controller.RequestChallenge();
            timeProvider.Advance(TimeSpan.FromSeconds(2));
            await lichess.AdditionalEvents.Writer.WriteAsync(new ChallengeEvent(new LichessChallenge("incoming", "Benny", false, "standard", "blitz")));
            await lichess.AcceptedCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(lichess.Accepted, Is.EqualTo(["incoming"]));
                Assert.That(lichess.Declined, Is.Empty);
                Assert.That(lichess.CreatedChallenges, Has.Count.EqualTo(1));
                Assert.That(File.Exists(historyPath), Is.False);
            });
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task AcceptsSupportedChallengeAndStartsGame()
    {
        var statusDisplay = new RecordingStatusDisplay();
        var lichess = new ServiceLichessClient([
            new ChallengeEvent(new LichessChallenge("c1", "Benny", false, "standard", "blitz", ChallengerRating: 2135)),
            new GameStartEvent("g1"),
            new GameFinishEvent("g1"),
            new UnknownAccountEvent("challengeCanceled")
        ]);
        var games = new RecordingGameController();
        var service = CreateService(lichess, games, statusDisplay: statusDisplay);

        await service.StartAsync(CancellationToken.None);
        await games.Called.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        Assert.That(statusDisplay.Statuses, Does.Contain("Challenge from Benny (2135): casual blitz"));

        Assert.Multiple(() =>
        {
            Assert.That(lichess.Accepted, Is.EqualTo(["c1"]));
            Assert.That(lichess.Declined, Is.Empty);
            Assert.That(games.GameIds, Is.EqualTo(["g1"]));
            Assert.That(games.FinishedGameIds, Is.EqualTo(["g1"]));
        });
    }

    [Test]
    public async Task RefreshesDashboardRatingsAfterGameCompletes()
    {
        var statusDisplay = new RecordingStatusDisplay();
        var lichess = new ServiceLichessClient([new GameStartEvent("g1")])
        {
            AccountResponses = new Queue<LichessAccount>(
            [
                new LichessAccount("alarm-bot", "AlarmBot") { Ratings = [new LichessRating("rapid", 2200, 70)] },
                new LichessAccount("alarm-bot", "AlarmBot") { Ratings = [new LichessRating("rapid", 2212, 71)] }
            ])
        };
        var service = CreateService(lichess, new RecordingGameController(), statusDisplay: statusDisplay);

        await service.StartAsync(CancellationToken.None);
        await statusDisplay.HeaderUpdated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        Assert.That(statusDisplay.Headers[^1].Ratings, Is.EqualTo([new LichessRating("rapid", 2212, 71)]));
    }

    [Test]
    public async Task RestartsAutoChallengeCountdownAfterGameCompletes()
    {
        var statusDisplay = new RecordingStatusDisplay();
        var lichess = new ServiceLichessClient([new GameStartEvent("g1")]);
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 10,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Rated Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, statusDisplay);

        await service.StartAsync(CancellationToken.None);
        await statusDisplay.CountdownShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        Assert.That(statusDisplay.Statuses[^1], Does.StartWith("Waiting for challenges... Auto challenge in "));
    }

    [Test]
    public async Task DeclinesUnsupportedChallenge()
    {
        var lichess = new ServiceLichessClient([
            new ChallengeEvent(new LichessChallenge("c1", "Benny", true, "standard", "blitz"))
        ]);
        var service = CreateService(lichess, new RecordingGameController());

        await service.StartAsync(CancellationToken.None);
        await lichess.DeclinedCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        Assert.That(lichess.Declined, Is.EqualTo([("c1", "casual")]));
    }

    [Test]
    public async Task IgnoresOutgoingChallenge()
    {
        var lichess = new ServiceLichessClient([
            new ChallengeEvent(new LichessChallenge("c1", "AlarmBot", false, "standard", "bullet", "alarm-bot", "Iceeman", "1+0")),
            new ChallengeEndedEvent("c1", "canceled")
        ]);
        var service = CreateService(lichess, new RecordingGameController());

        await service.StartAsync(CancellationToken.None);
        await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.StopAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.Accepted, Is.Empty);
            Assert.That(lichess.Declined, Is.Empty);
        });
    }

    [Test]
    public async Task AutomaticallyChallengesEligibleOnlineBotWithConfiguredProfile()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([]) { OnlineBots = [new OnlineBot("alarm-bot", "AlarmBot"), new OnlineBot("opponent", "OpponentBot")] };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            Profiles =
            [
                new AutoBotChallengeProfileOptions { Name = "Disabled Bullet", Mode = "casual", Variant = "standard", InitialSeconds = 60, IncrementSeconds = 1 },
                new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz", Mode = "casual", Variant = "standard", InitialSeconds = 180, IncrementSeconds = 2 }
            ]
        };
        var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFileAsync(historyPath);
            await service.StopAsync(CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(lichess.CreatedChallenges, Is.EqualTo([
                    ("OpponentBot", new BotChallengeRequest(false, "standard", 180, 2))
                ]));
                Assert.That(File.ReadAllText(historyPath), Does.Contain("opponent"));
                Assert.That(File.ReadAllText(historyPath), Does.Contain("Cooldown after challenging OpponentBot with profile Casual Blitz"));
            });
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task SendsAutomaticChallengeImmediatelyWhenRequested()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var controller = new AutoChallengeController(true);
        var statusDisplay = new RecordingStatusDisplay();
        var lichess = new ServiceLichessClient([]) { OnlineBots = [new OnlineBot("opponent", "OpponentBot")] };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 60,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, statusDisplay, autoChallengeController: controller);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await statusDisplay.CountdownShown.Task.WaitAsync(TimeSpan.FromSeconds(2));
            controller.RequestChallenge();
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["OpponentBot"]));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task LoadsPersistentOpponentCooldownBeforeMatchmakingStarts()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 8, 11, 10, 0, 0, TimeSpan.Zero));
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var expiresAt = timeProvider.GetUtcNow().AddHours(1).ToString("O");
        await File.WriteAllTextAsync(historyPath, $"{{\"OpponentCooldowns\":[{{\"Key\":\"opponent\",\"ExpiresAt\":\"{expiresAt}\"}}],\"DeclineRestrictions\":[]}}");
        var lichess = new ServiceLichessClient([]) { OnlineBots = [new OnlineBot("opponent", "OpponentBot")] };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: timeProvider);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(2));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges, Is.Empty);
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [TestCase(29, 0, "ultraBullet")]
    [TestCase(30, 0, "bullet")]
    [TestCase(120, 1, "bullet")]
    [TestCase(120, 2, "blitz")]
    [TestCase(179, 0, "bullet")]
    [TestCase(180, 0, "blitz")]
    [TestCase(479, 0, "blitz")]
    [TestCase(480, 0, "rapid")]
    [TestCase(1499, 0, "rapid")]
    [TestCase(1500, 0, "classical")]
    [TestCase(180, 0, "chess960", "chess960")]
    public async Task AutomaticallyChallengesOnlyBotMatchingConfiguredRatingLimits(int initialSeconds, int incrementSeconds, string performance, string variant = "standard")
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            Account = new LichessAccount("alarm-bot", "AlarmBot") { Ratings = [new LichessRating(performance, 1700)] },
            OnlineBots =
            [
                new OnlineBot("below", "Below") { Ratings = [new LichessRating(performance, 1400)] },
                new OnlineBot("above", "Above") { Ratings = [new LichessRating(performance, 2100)] },
                new OnlineBot("different", "Different") { Ratings = [new LichessRating(performance, 1950)] },
                new OnlineBot("unrated", "Unrated"),
                new OnlineBot("eligible", "Eligible") { Ratings = [new LichessRating(performance, 1800)] }
            ]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            MinRating = 1500,
            MaxRating = 2000,
            MaxRatingDifference = 200,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Rating limits", Variant = variant, InitialSeconds = initialSeconds, IncrementSeconds = incrementSeconds }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges, Is.EqualTo(new[] { ("Eligible", new BotChallengeRequest(false, variant, initialSeconds, incrementSeconds)) }));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task AutomaticallyChallengesWithoutOwnRatingDespiteMaximumRatingDifference(bool hasOtherRating, bool opponentHasRating)
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            Account = new LichessAccount("alarm-bot", "AlarmBot") { Ratings = hasOtherRating ? [new LichessRating("blitz", 1700)] : [] },
            OnlineBots =
            [
                new OnlineBot("alarm-bot", "AlarmBot"),
                new OnlineBot("eligible", "Eligible") { Ratings = opponentHasRating ? [new LichessRating("ultraBullet", 2300)] : [] }
            ]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            MaxRatingDifference = 300,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "UltraBullet", InitialSeconds = 15, IncrementSeconds = 0 }]
        };
        using var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["Eligible"]));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            File.Delete(historyPath);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AutomaticallyChallengesWithoutOwnRatingWhileEnforcingOpponentRatingLimits(bool useProfileLimits)
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots =
            [
                new OnlineBot("below", "Below") { Ratings = [new LichessRating("ultraBullet", 1400)] },
                new OnlineBot("above", "Above") { Ratings = [new LichessRating("ultraBullet", 2100)] },
                new OnlineBot("unrated", "Unrated"),
                new OnlineBot("eligible", "Eligible") { Ratings = [new LichessRating("ultraBullet", 1800)] }
            ]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            MinRating = useProfileLimits ? null : 1500,
            MaxRating = useProfileLimits ? null : 2000,
            MaxRatingDifference = useProfileLimits ? null : 200,
            Profiles =
            [
                new AutoBotChallengeProfileOptions
                {
                    Enabled = true,
                    Name = "UltraBullet",
                    InitialSeconds = 15,
                    IncrementSeconds = 0,
                    MinRating = useProfileLimits ? 1500 : null,
                    MaxRating = useProfileLimits ? 2000 : null,
                    MaxRatingDifference = useProfileLimits ? 200 : null
                }
            ]
        };
        using var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["Eligible"]));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task AutomaticallyChallengesBotClosestToOwnRatingForProfileTimeControl()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            Account = new LichessAccount("alarm-bot", "AlarmBot")
            {
                Ratings = [new LichessRating("blitz", 1700), new LichessRating("rapid", 2200)]
            },
            OnlineBots =
            [
                new OnlineBot("closest-blitz", "ClosestBlitz") { Ratings = [new LichessRating("blitz", 1701), new LichessRating("rapid", 1800)] },
                new OnlineBot("closest-rapid", "ClosestRapid") { Ratings = [new LichessRating("blitz", 1900), new LichessRating("rapid", 2210)] },
                new OnlineBot("unrated", "Unrated")
            ]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Rated Rapid", Mode = "rated", InitialSeconds = 600 }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["ClosestRapid"]));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task ProfileRatingLimitOverridesGlobalLimit()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("eligible", "Eligible") { Ratings = [new LichessRating("blitz", 1800)] }]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            MinRating = 1900,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz", InitialSeconds = 180, IncrementSeconds = 2, MinRating = 1700 }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["Eligible"]));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task ShowsCountdownUntilAutomaticChallengeSearchStarts()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var statusDisplay = new RecordingStatusDisplay();
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 10,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(new ServiceLichessClient([]), new RecordingGameController(), options, statusDisplay);

        await service.StartAsync(CancellationToken.None);
        await Task.Yield();
        await service.StopAsync(CancellationToken.None);

        Assert.That(statusDisplay.Statuses, Does.Contain("Waiting for challenges... Auto challenge in 10s"));
    }

    [Test]
    public async Task CachesOnlineBotsBetweenAutomaticChallengeSearches()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 8, 11, 10, 0, 0, TimeSpan.Zero));
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("alarm-bot", "AlarmBot")]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            OnlineBotsCacheSeconds = 60,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: timeProvider);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await AdvanceAsync(timeProvider, TimeSpan.FromSeconds(3));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.OnlineBotsRequestCount, Is.EqualTo(1));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task PersistsImmediateChallengeRejectionWithoutFailingMatchmakingLoop()
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("opponent", "OpponentBot")],
            ChallengeException = new ChallengeCreationException(System.Net.HttpStatusCode.BadRequest, "This player does not accept casual challenges")
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 1,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await WaitForFileAsync(historyPath);
            await service.StopAsync(CancellationToken.None);

            Assert.That(File.ReadAllText(historyPath), Does.Contain("OpponentBot rejected the challenge request: This player does not accept casual challenges"));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [TestCase("declined")]
    [TestCase("canceled")]
    public async Task WaitsForIdleDelayAfterOutgoingChallengeEnds(string reason)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 8, 13, 10, 0, 0, TimeSpan.Zero));
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([
            new ChallengeEvent(new LichessChallenge("declined", "AlarmBot", false, "standard", "blitz", "alarm-bot", "FirstBot")),
            new ChallengeEndedEvent("declined", reason, reason == "declined" ? "rated" : string.Empty)
        ])
        {
            OnlineBots = [new OnlineBot("next", "NextBot")]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 30,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: timeProvider);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.That(lichess.CreatedChallenges, Is.Empty);

            timeProvider.Advance(TimeSpan.FromSeconds(29));
            await Task.Delay(20);
            Assert.That(lichess.CreatedChallenges, Is.Empty);

            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username), Is.EqualTo(["NextBot"]));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [Test]
    public async Task WaitsForIdleDelayAfterTimeout()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 8, 11, 10, 0, 0, TimeSpan.Zero));
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("first", "FirstBot"), new OnlineBot("second", "SecondBot")]
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 3,
            ChallengeTimeoutSeconds = 5,
            OnlineBotsCacheSeconds = 60,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Casual Blitz" }]
        };
        var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: timeProvider);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(TimeSpan.FromSeconds(1));
            timeProvider.Advance(TimeSpan.FromSeconds(3));
            await lichess.ChallengeCreated.Task.WaitAsync(TimeSpan.FromSeconds(1));

            for (var second = 0; second < 10 && lichess.TwoChallengesCreated.Task.IsCompleted is false; second++)
            {
                timeProvider.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(10);
            }

            await lichess.TwoChallengesCreated.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await service.StopAsync(CancellationToken.None);

            Assert.That(lichess.CreatedChallenges.Select(challenge => challenge.Username).Distinct().Count(), Is.EqualTo(2));
        }
        finally
        {
            File.Delete(historyPath);
        }
    }

    [TestCase("casual", "only accepts casual games")]
    [TestCase("rated", "only accepts rated games")]
    [TestCase("tooFast", "the time control is too fast")]
    [TestCase("noBot", "challenges from bots are not accepted")]
    [TestCase("somethingNew", "Lichess reported 'somethingNew'")]
    public async Task PersistsAutomaticChallengeDeclineReason(string reason, string expected)
    {
        var history = await RunChallengeHistoryScenarioAsync(followup: new ChallengeEndedEvent("auto-challenge", "declined", reason));
        var restriction = history.GetProperty("DeclineRestrictions").EnumerateArray().Single();

        Assert.That(restriction.GetProperty("Reason").GetString(), Is.EqualTo($"OpponentBot declined the challenge: {expected}"));
    }

    [TestCase("variant", "chess960", true)]
    [TestCase("standard", "chess960", true)]
    [TestCase("later", "chess960", false)]
    [TestCase("tooFast", "chess960", false)]
    [TestCase("variant", "standard", false)]
    public async Task OnlyExplicitChess960VariantDeclinesArePermanent(string reason, string variant, bool permanent)
    {
        var history = await RunChallengeHistoryScenarioAsync(followup: new ChallengeEndedEvent("auto-challenge", "declined", reason), variant: variant);
        var restriction = history.GetProperty("DeclineRestrictions").EnumerateArray().Single();

        Assert.That(restriction.GetProperty("ExpiresAt").GetDateTimeOffset(), Is.EqualTo(permanent ? DateTimeOffset.MaxValue : new DateTimeOffset(2026, 8, 10, 8, 0, 0, TimeSpan.Zero)));

        if (permanent)
        {
            Assert.That(restriction.GetProperty("Key").GetString(), Is.EqualTo("opponent|variant|chess960"));
        }
    }

    [Test]
    public async Task RecordsAChess960DeclineBeforeTheChallengeRequestReturns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var clock = new FakeTimeProvider();
        var controller = new AutoChallengeController(true);
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("opponent", "OpponentBot")],
            ChallengeResponse = response.Task
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 60,
            AutoChallengeStatePath = path,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Chess960", Variant = "chess960" }]
        };
        using var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: clock, autoChallengeController: controller);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await service.StartAsync(timeout.Token);
            await lichess.AllEventsRead.Task.WaitAsync(timeout.Token);
            controller.RequestChallenge();
            await lichess.ChallengeCreated.Task.WaitAsync(timeout.Token);
            await lichess.AdditionalEvents.Writer.WriteAsync(new ChallengeEvent(new LichessChallenge("fast", "AlarmBot", false, "chess960", "blitz", "alarm-bot", "OpponentBot")), timeout.Token);
            await lichess.AdditionalEvents.Writer.WriteAsync(new ChallengeEndedEvent("fast", "declined", "variant"), timeout.Token);
            await WaitForFileAsync(path);
            using var history = JsonDocument.Parse(await File.ReadAllTextAsync(path, timeout.Token));

            Assert.Multiple(() =>
            {
                Assert.That(history.RootElement.GetProperty("DeclineRestrictions")[0].GetProperty("ExpiresAt").GetDateTimeOffset(), Is.EqualTo(DateTimeOffset.MaxValue));
                Assert.That(history.RootElement.GetProperty("OpponentCooldowns").GetArrayLength(), Is.Zero);
            });
        }
        finally
        {
            response.TrySetResult("fast");
            await service.StopAsync(CancellationToken.None);
            File.Delete(path);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestartSkipsChess960ProfilesForADeniedBotAndStillChallengesInStandard(bool legacyRestriction)
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var savedHistory = legacyRestriction
            ? """{"OpponentCooldowns":[],"DeclineRestrictions":[{"Key":"opponent|variant|chess960","ExpiresAt":"2026-08-10T08:00:00Z"}]}"""
            : (await RunChallengeHistoryScenarioAsync(followup: new ChallengeEndedEvent("auto-challenge", "declined", "variant"), variant: "chess960")).GetRawText();

        await File.WriteAllTextAsync(historyPath, savedHistory);
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 8, 10, 8, 0, 0, TimeSpan.Zero));
        var controller = new AutoChallengeController(true);
        var lichess = new ServiceLichessClient([]) { OnlineBots = [new OnlineBot("opponent", "OpponentBot")] };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 60,
            AutoChallengeStatePath = historyPath,
            Profiles =
            [
                new AutoBotChallengeProfileOptions { Enabled = true, Name = "Chess960 Bullet", Variant = "chess960", InitialSeconds = 60 },
                new AutoBotChallengeProfileOptions { Enabled = true, Name = "Chess960 Rapid", Variant = "chess960", InitialSeconds = 600 },
                new AutoBotChallengeProfileOptions { Enabled = true, Name = "Standard", Variant = "standard" }
            ]
        };
        using var service = CreateService(lichess, new RecordingGameController(), options, timeProvider: clock, autoChallengeController: controller);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await service.StartAsync(timeout.Token);
            await lichess.AllEventsRead.Task.WaitAsync(timeout.Token);
            controller.RequestChallenge();
            await lichess.ChallengeCreated.Task.WaitAsync(timeout.Token);

            Assert.That(lichess.CreatedChallenges.Single().Challenge.Variant, Is.EqualTo("standard"));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            File.Delete(historyPath);
        }
    }

    [TestCase("Challenges from bots are not accepted", "2026-08-10T08:00:00Z")]
    [TestCase("Please wait until 2026-08-10T06:39:44.221Z to challenge them.", "2026-08-10T06:39:44.221Z")]
    public async Task PersistsChallengeRejectionExpiry(string reason, string expectedExpiry)
    {
        var history = await RunChallengeHistoryScenarioAsync(rejection: reason);
        var restriction = history.GetProperty("DeclineRestrictions").EnumerateArray().Single();

        Assert.That(restriction.GetProperty("ExpiresAt").GetDateTimeOffset(), Is.EqualTo(DateTimeOffset.Parse(expectedExpiry)));
    }

    [Test]
    public async Task PersistsOpponentFirstMoveTimeoutWithConfiguredRetention()
    {
        var history = await RunChallengeHistoryScenarioAsync(followup: new GameStartEvent("game"), completion: new GameCompletion(60));
        var cooldown = history.GetProperty("OpponentCooldowns").EnumerateArray().Single();

        Assert.Multiple(() =>
        {
            Assert.That(cooldown.GetProperty("ExpiresAt").GetDateTimeOffset(), Is.EqualTo(new DateTimeOffset(2026, 8, 10, 8, 0, 0, TimeSpan.Zero)));
            Assert.That(cooldown.GetProperty("Reason").GetString(), Is.EqualTo("OpponentBot did not make the first move within 60 seconds after automatic challenge with profile Rated Blitz"));
        });
    }

    private static async Task<JsonElement> RunChallengeHistoryScenarioAsync(string? rejection = null, AccountEvent? followup = null, GameCompletion? completion = null, string variant = "standard")
    {
        var historyPath = Path.Combine(Path.GetTempPath(), $"auto-bot-challenge-{Guid.NewGuid():N}.json");
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 8, 9, 22, 0, 0, TimeSpan.FromHours(2)));
        var controller = new AutoChallengeController(true);
        var lichess = new ServiceLichessClient([])
        {
            OnlineBots = [new OnlineBot("opponent", "OpponentBot")],
            ChallengeException = rejection is null ? null : new ChallengeCreationException(System.Net.HttpStatusCode.BadRequest, rejection)
        };
        var options = new AutoBotChallengeOptions
        {
            Enabled = true,
            IdleDelaySeconds = 60,
            DeclineHistoryRetentionHours = 12,
            AutoChallengeStatePath = historyPath,
            Profiles = [new AutoBotChallengeProfileOptions { Enabled = true, Name = "Rated Blitz", Mode = "rated", Variant = variant }]
        };
        using var service = CreateService(lichess, new RecordingGameController { Completion = completion ?? new GameCompletion() }, options, timeProvider: timeProvider, autoChallengeController: controller);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            await service.StartAsync(CancellationToken.None);
            await lichess.AllEventsRead.Task.WaitAsync(cancellation.Token);
            controller.RequestChallenge();
            await lichess.ChallengeCreated.Task.WaitAsync(cancellation.Token);
            await WaitForFileAsync(historyPath);

            if (followup is not null)
            {
                await lichess.AdditionalEvents.Writer.WriteAsync(followup, cancellation.Token);
            }

            var expectedReason = rejection is not null ? "rejected the challenge request" : completion is not null ? "did not make the first move" : "declined the challenge";

            while (true)
            {
                using var history = JsonDocument.Parse(await File.ReadAllTextAsync(historyPath, cancellation.Token));

                if (history.RootElement.GetRawText().Contains(expectedReason, StringComparison.Ordinal))
                {
                    return history.RootElement.Clone();
                }

                await Task.Delay(20, cancellation.Token);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            File.Delete(historyPath);
        }
    }

    private static async Task WaitForFileAsync(string path)
    {
        var timeout = DateTimeOffset.UtcNow.AddSeconds(2);

        while (File.Exists(path) is false && DateTimeOffset.UtcNow < timeout)
        {
            await Task.Delay(20);
        }

        Assert.That(File.Exists(path), Is.True);
    }

    private static async Task AdvanceAsync(FakeTimeProvider timeProvider, TimeSpan duration)
    {
        for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromSeconds(1))
        {
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }
    }

    private static LichessBridgeService CreateService(ServiceLichessClient lichess, IGameController gameController, AutoBotChallengeOptions? autoBotChallenge = null, RecordingStatusDisplay? statusDisplay = null, TimeProvider? timeProvider = null, IAutoChallengeController? autoChallengeController = null)
    {
        var filter = new ChallengeFilter(Options.Create(new LichessOptions
        {
            ChallengeFilter = new ChallengeFilterOptions
            {
                Modes = ["casual"],
                Variants = ["standard"],
                Speeds = ["blitz", "rapid"]
            }
        }));
        var engineOptions = Options.Create(new EngineOptions { Path = "fake-engine", Name = "Alarm", Ponder = true });
        var lichessOptions = Options.Create(new LichessOptions
        {
            ChallengeFilter = new ChallengeFilterOptions
            {
                Modes = ["casual"],
                Variants = ["standard"],
                Speeds = ["blitz", "rapid"]
            }
        });

        var autoChallengeOptions = autoBotChallenge ?? new AutoBotChallengeOptions();

        return new LichessBridgeService(lichess, filter, gameController, statusDisplay ?? new RecordingStatusDisplay(), new QuitController(), autoChallengeController ?? new AutoChallengeController(autoChallengeOptions.Enabled), new RecordingApplicationLifetime(), engineOptions, lichessOptions, Options.Create(autoChallengeOptions), timeProvider ?? TimeProvider.System, NullLogger<LichessBridgeService>.Instance);
    }

    private sealed class ServiceLichessClient(IReadOnlyList<AccountEvent> events) : ILichessClient
    {
        public Dictionary<string, Exception> ResponseExceptions { get; } = [];
        public int StreamConnections { get; private set; }
        public TaskCompletionSource AcceptedCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<AccountEvent> AdditionalEvents { get; } = Channel.CreateUnbounded<AccountEvent>();
        public List<string> Accepted { get; } = [];
        public List<(string Id, string Reason)> Declined { get; } = [];
        public IReadOnlyList<OnlineBot> OnlineBots { get; init; } = [];
        public int OnlineBotsRequestCount { get; private set; }
        public LichessAccount Account { get; init; } = new("alarm-bot", "AlarmBot");
        public Queue<LichessAccount>? AccountResponses { get; init; }
        public List<(string Username, BotChallengeRequest Challenge)> CreatedChallenges { get; } = [];
        public TaskCompletionSource DeclinedCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllEventsRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ChallengeCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TwoChallengesCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? ChallengeException { get; init; }
        public Task<string>? ChallengeResponse { get; init; }
        public Func<CancellationToken, Task<LichessAccount>>? AccountRequest { get; init; }

        public Task<LichessAccount> GetAccountAsync(CancellationToken cancellationToken) => AccountRequest is not null ? AccountRequest(cancellationToken) : Task.FromResult(AccountResponses is { Count: > 0 } ? AccountResponses.Dequeue() : Account);

        public async IAsyncEnumerable<AccountEvent> StreamAccountEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            StreamConnections++;

            foreach (var accountEvent in events)
            {
                yield return accountEvent;
            }

            AllEventsRead.TrySetResult();

            await foreach (var accountEvent in AdditionalEvents.Reader.ReadAllAsync(cancellationToken))
            {
                yield return accountEvent;
            }
        }

        public IAsyncEnumerable<GameStreamEvent> StreamGameAsync(string gameId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AcceptChallengeAsync(string challengeId, CancellationToken cancellationToken)
        {
            if (ResponseExceptions.TryGetValue(challengeId, out var exception))
            {
                return Task.FromException(exception);
            }

            Accepted.Add(challengeId);
            AcceptedCalled.TrySetResult();

            return Task.CompletedTask;
        }

        public Task DeclineChallengeAsync(string challengeId, string reason, CancellationToken cancellationToken)
        {
            if (ResponseExceptions.TryGetValue(challengeId, out var exception))
            {
                return Task.FromException(exception);
            }

            Declined.Add((challengeId, reason));
            DeclinedCalled.TrySetResult();
            return Task.CompletedTask;
        }

        public Task SendChatMessageAsync(string gameId, string message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task PlayMoveAsync(string gameId, ChessMove move, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task AbortGameAsync(string gameId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ResignGameAsync(string gameId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string> ExportPgnAsync(string gameId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<OnlineBot>> GetOnlineBotsAsync(CancellationToken cancellationToken)
        {
            OnlineBotsRequestCount++;
            return Task.FromResult(OnlineBots);
        }

        public Task<string> CreateChallengeAsync(string username, BotChallengeRequest challenge, CancellationToken cancellationToken)
        {
            CreatedChallenges.Add((username, challenge));
            ChallengeCreated.TrySetResult();

            if (CreatedChallenges.Count >= 2)
            {
                TwoChallengesCreated.TrySetResult();
            }

            if (ChallengeException is not null)
            {
                return Task.FromException<string>(ChallengeException);
            }

            return ChallengeResponse?.WaitAsync(cancellationToken) ?? Task.FromResult("auto-challenge");
        }

        public Task CancelChallengeAsync(string challengeId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingGameController : IGameController
    {
        public List<string> GameIds { get; } = [];
        public List<string> FinishedGameIds { get; } = [];
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondGameStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GameCompletion Completion { get; init; } = new();

        public Task<GameCompletion> PlayAsync(string gameId, LichessAccount account, CancellationToken cancellationToken)
        {
            GameIds.Add(gameId);
            Called.TrySetResult();

            if (GameIds.Count is 2)
            {
                SecondGameStarted.TrySetResult();
            }

            return Task.FromResult(Completion);
        }

        public bool NotifyGameFinished(string gameId)
        {
            FinishedGameIds.Add(gameId);

            return true;
        }

        public Task<ResignationRequestResult> RequestResignationAsync(CancellationToken cancellationToken) => Task.FromResult(ResignationRequestResult.NoActiveGame);

        public Task<ResignationRequestResult> ConfirmResignationAsync(bool confirmed, CancellationToken cancellationToken) => Task.FromResult(ResignationRequestResult.NoActiveGame);
    }

    private sealed class RecordingStatusDisplay : IStatusDisplay
    {
        public List<string> Statuses { get; } = [];
        public List<StatusHeader> Headers { get; } = [];
        public TaskCompletionSource HeaderUpdated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CountdownShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RateLimitCountdownShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void UpdateClock(GameClockStatus? clock) { }

        public void ShowHeader(StatusHeader header)
        {
            Headers.Add(header);

            if (Headers.Count >= 2)
            {
                HeaderUpdated.TrySetResult();
            }
        }

        public void ShowGame(GameStatus game)
        {
        }

        public void ShowAnalysis(EngineAnalysis? analysis)
        {
        }

        public void ShowSearchStatus(EngineSearchStatus? searchStatus)
        {
        }

        public void ShowHint(string? hint)
        {
        }

        public void ClearGame()
        {
        }

        public void Show(string status)
        {
            Statuses.Add(status);

            if (status is "Waiting for challenges... Auto challenge in 62s")
            {
                RateLimitCountdownShown.TrySetResult();
            }

            if (status.StartsWith("Waiting for challenges... Auto challenge in ", StringComparison.Ordinal))
            {
                CountdownShown.TrySetResult();
            }
        }

        public void ShowQuit(bool requested)
        {
        }

        public void ShowResign(ResignationRequestResult result)
        {
        }

        public void ShowLogs(IReadOnlyList<DashboardLogEntry> entries)
        {
        }
    }

    private sealed class RecordingApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource started = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly CancellationTokenSource stopped = new();

        public CancellationToken ApplicationStarted => started.Token;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => stopped.Token;

        public void StopApplication()
        {
            stopping.Cancel();
        }
    }
}
