using System.Runtime.CompilerServices;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Engine;
using DotNetLab.LichessBridge.Game;
using DotNetLab.LichessBridge.Lichess;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Tests;

public sealed class GameControllerTests
{
    [Test]
    public async Task PassesCoordinateHistoryToDisplayWithoutPreparingSan()
    {
        var display = new RecordingStatusDisplay(formatGame: false);
        var game = CreateFullGame(state: CreateState(["e2e4", "e7e5", "g1f3", "b8c6"], 300_000, 300_000, "draw"));
        var controller = CreateController(new FakeLichessClient([game]), new FakeEngine([]), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(display.Games.Single().LastMove, Is.EqualTo("b8c6"));
            Assert.That(display.Games.Single().MoveHistory, Is.EqualTo(game.State.Moves));
            Assert.That(new GameStatusFormatter().Format(display.Games.Single()).LastMove, Is.EqualTo("2. ...Nc6"));
        });
    }

    private string pgnDirectory = string.Empty;
    private string pgnPath = string.Empty;

    [SetUp]
    public void SetUp()
    {
        pgnDirectory = Path.Combine(Path.GetTempPath(), $"LichessBridge-{Guid.NewGuid():N}");
        pgnPath = Path.Combine(pgnDirectory, "games.pgn");
        Directory.CreateDirectory(pgnDirectory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(pgnDirectory, recursive: true);
    }

    [TestCase(120, 1, "2+1")]
    [TestCase(300, 3, "5+3")]
    [TestCase(90, 1, "1:30+1")]
    public async Task ShowsTimeControlInGameStatus(int initialSeconds, int incrementSeconds, string expected)
    {
        var display = new RecordingStatusDisplay();
        var game = CreateFullGame(state: CreateState([], 300_000, 300_000, "mate", ChessColor.White)) with { InitialSeconds = initialSeconds, IncrementSeconds = incrementSeconds };
        var controller = CreateController(new FakeLichessClient([game]), new FakeEngine([]), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(display.Games.Single().TimeControl, Is.EqualTo(expected));
    }

    [TestCase(60_000, true, 1500, 58_500)]
    [TestCase(60_000, false, 1500, 60_000)]
    [TestCase(1000, true, 2000, 0)]
    public void AdjustsOnlyActiveClock(int milliseconds, bool active, int elapsedMilliseconds, int expected)
    {
        var adjusted = StatusFormatter.AdjustClock(milliseconds, active, TimeSpan.FromMilliseconds(elapsedMilliseconds));

        Assert.That(adjusted, Is.EqualTo(expected));
    }

    [TestCase(new string[] { }, "-")]
    [TestCase(new[] { "e2e4" }, "1. e4")]
    [TestCase(new[] { "e2e4", "e7e5" }, "1. ...e5")]
    [TestCase(new[] { "e2e4", "d7d5", "e4d5" }, "2. exd5")]
    public async Task ShowsLastMoveInGameStatus(string[] moveValues, string expected)
    {
        var display = new RecordingStatusDisplay();
        var game = CreateFullGame(state: CreateState(moveValues, 300_000, 300_000, "mate", ChessColor.White));
        var controller = CreateController(new FakeLichessClient([game]), new FakeEngine([]), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(display.Games.Single().LastMove, Is.EqualTo(expected));
    }

    [Test]
    public async Task ShowsCorrectLastMoveAcrossSnapshotsDuplicatesAndChangedHistory()
    {
        var display = new RecordingStatusDisplay();
        var initial = CreateFullGame(state: CreateState(["e2e4"], 300_000, 300_000));
        var events = new GameStreamEvent[]
        {
            initial,
            new GameStateEvent(initial.State),
            initial with { State = initial.State with { BlackTimeMilliseconds = 299_000 } },
            new GameStateEvent(CreateState(["e2e4", "e7e5", "g1f3"], 299_000, 299_000)),
            new GameStateEvent(initial.State),
            new GameStateEvent(CreateState(["d2d4"], 299_000, 299_000)),
            new GameStateEvent(CreateState([], 299_000, 299_000, "draw"))
        };
        var controller = CreateController(new FakeLichessClient(events), new FakeEngine([]), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(display.Games.Select(game => game.LastMove), Is.EqualTo(new[] { "1. e4", "1. e4", "1. e4", "2. Nf3", "1. e4", "1. d4", "-" }));
    }

    [TestCase("e2e4 e7e5 g1f3 b8c6 f1c4 g8f6 e1g1", "4. O-O")]
    [TestCase("e2e4 a7a6 e4e5 d7d5 e5d6", "3. exd6")]
    [TestCase("f2f3 e7e5 g2g4 d8h4", "2. ...Qh4#")]
    [TestCase("a2a4 h7h5 a4a5 h5h4 a5a6 h4h3 a6b7 h3g2 b7a8q", "5. bxa8=Q")]
    [TestCase("g1f3 g8f6 d2d4 d7d5 b1d2 b8c6 f3g5 e7e6 g5f3", "5. Ngf3")]
    public async Task ShowsSpecialMoveNotationAcrossIncrementalUpdates(string moveHistory, string expected)
    {
        var moves = moveHistory.Split(' ');
        var events = new List<GameStreamEvent> { CreateFullGame() };

        for (var ply = 1; ply <= moves.Length; ply++)
        {
            events.Add(new GameStateEvent(CreateState(moves[..ply], 300_000, 300_000, ply == moves.Length ? "draw" : "started")));
        }

        var display = new RecordingStatusDisplay();
        var engineMoves = moves.Where((move, ply) => ply % 2 is 0).Select(move => new ChessMove(move));
        var controller = CreateController(new FakeLichessClient(events), new FakeEngine(engineMoves), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(display.Games.Last().LastMove, Is.EqualTo(expected));
    }

    [Test]
    public async Task UsesChangedEarlierHistoryWhenLastMoveIsUnchanged()
    {
        var display = new RecordingStatusDisplay();
        var changedPosition = CreateState(["d2d4", "d7d5", "g1f3", "b8c6", "e2e4"], 300_000, 300_000);
        var events = new GameStreamEvent[]
        {
            CreateFullGame(state: CreateState(["e2e4", "e7e5", "g1f3"], 300_000, 300_000)),
            new GameStateEvent(CreateState(["d2d4", "d7d5", "g1f3"], 300_000, 300_000)),
            new GameStateEvent(changedPosition),
            new GameStateEvent(changedPosition with { Status = "draw" })
        };
        var controller = CreateController(new FakeLichessClient(events), new FakeEngine([]), statusDisplay: display);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(display.Games.Select(game => game.LastMove), Is.EqualTo(new[] { "2. Nf3", "2. Nf3", "3. e4", "3. e4" }));
    }

    [Test]
    public async Task PlaysWhiteGameReportsResultAndSavesPgn()
    {
        var lichess = new FakeLichessClient(CreateWhiteGame());
        var engine = new FakeEngine([new ChessMove("e2e4"), new ChessMove("g1f3")]);
        var controller = CreateController(lichess, engine);

        await controller.PlayAsync("game1", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.PlayedMoves, Is.EqualTo([new ChessMove("e2e4"), new ChessMove("g1f3")]));
            Assert.That(engine.Positions, Has.Count.EqualTo(2));
            Assert.That(engine.Result?.Result, Is.EqualTo("1-0"));
            Assert.That(engine.Stopped, Is.True);
            Assert.That(lichess.ChatMessages, Is.EqualTo(["Good luck!", "Good game!"]));
            Assert.That(File.ReadAllText(pgnPath), Is.EqualTo($"[Result \"1-0\"]{Environment.NewLine}{Environment.NewLine}"));
        });
    }

    [TestCase(System.Net.HttpStatusCode.BadGateway)]
    [TestCase(System.Net.HttpStatusCode.ServiceUnavailable)]
    [TestCase(System.Net.HttpStatusCode.GatewayTimeout)]
    [TestCase(System.Net.HttpStatusCode.RequestTimeout)]
    [TestCase(System.Net.HttpStatusCode.TooManyRequests)]
    [TestCase(null)]
    public async Task ReconnectsAfterTransientMoveFailure(System.Net.HttpStatusCode? statusCode)
    {
        var lichess = new FakeLichessClient([CreateFullGame(), new GameStateEvent(CreateState(["e2e4"], 300_000, 300_000, "mate", ChessColor.White))]) { MoveException = new HttpRequestException("connection failed", null, statusCode) };
        var controller = CreateController(lichess, new FakeEngine([new ChessMove("e2e4"), new ChessMove("e2e4")]));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.PlayAsync("game", CreateAccount(), cancellation.Token);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.StreamCount, Is.EqualTo(2));
            Assert.That(lichess.ResignedGames, Is.Empty);
        });
    }

    [TestCase(true, 1, 0)]
    [TestCase(false, 1, 1)]
    [TestCase(false, 2, 0)]
    public async Task RefreshesAfterRejectedMoveAndRetriesAtMostOnce(bool alreadyFinished, int rejectedMoves, int acceptedMoves)
    {
        var initialGame = CreateFullGame();
        var finalState = new GameStateEvent(initialGame.State with { Status = "draw" });
        var lichess = new FakeLichessClient([initialGame])
        {
            MoveException = new HttpRequestException("move rejected", null, System.Net.HttpStatusCode.BadRequest),
            RejectedMoveCount = rejectedMoves,
            ReconnectedEvents = alreadyFinished ? [initialGame with { State = finalState.State }] : [initialGame, new GameStateEvent(initialGame.State), finalState]
        };
        var engine = new FakeEngine([new ChessMove("e2e4"), new ChessMove("d2d4")]);
        var controller = CreateController(lichess, engine);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await controller.PlayAsync("game", CreateAccount(), cancellation.Token);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.StreamCount, Is.EqualTo(2));
            Assert.That(lichess.MoveAttempts, Is.EqualTo(rejectedMoves + acceptedMoves));
            Assert.That(lichess.PlayedMoves, Has.Count.EqualTo(acceptedMoves));
            Assert.That(lichess.ResignedGames, Is.Empty);
            Assert.That(engine.Result?.Result, Is.EqualTo("1/2-1/2"));
        });
    }

    [TestCase("alarm-bot", "opponent", 1825, 1740, 1825, 1740)]
    [TestCase("opponent", "alarm-bot", 1825, 1740, 1740, 1825)]
    [TestCase("alarm-bot", "opponent", null, 1740, 0, 1740)]
    [TestCase("opponent", "alarm-bot", null, 1740, 1740, 0)]
    public async Task SendsEngineRatingBeforeOpponentRating(string whiteId, string blackId, int? whiteRating, int? blackRating, int expectedEngineRating, int expectedOpponentRating)
    {
        var game = CreateFullGame(whiteId: whiteId, blackId: blackId, state: CreateState([], 1_000, 1_000, "draw")) with { WhiteRating = whiteRating, BlackRating = blackRating };
        var engine = new FakeEngine([]);
        var controller = CreateController(new FakeLichessClient([game]), engine);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(engine.Ratings, Is.EqualTo((expectedEngineRating, expectedOpponentRating)));
    }

    [Test]
    public async Task PlaysAsBlackAfterOpponentsOpeningMove()
    {
        var lichess = new FakeLichessClient(CreateBlackGame());
        var engine = new FakeEngine([new ChessMove("e7e5")]);
        var controller = CreateController(lichess, engine);

        await controller.PlayAsync("game2", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.PlayedMoves, Is.EqualTo([new ChessMove("e7e5")]));
            Assert.That(engine.Result?.Result, Is.EqualTo("0-1"));
        });
    }

    [Test]
    public async Task RestartsEngineAndResumesCurrentGameWhenProcessStops()
    {
        var lichess = new FakeLichessClient(CreateWhiteGame());
        var replacement = new FakeEngine([new ChessMove("e2e4"), new ChessMove("g1f3")]);
        var engines = new Queue<IChessEngine>([new StoppedEngine(), replacement]);
        var controller = new GameController(lichess, new SequenceEngineFactory(engines), Options.Create(new GamesOptions { PgnPath = pgnPath }), Options.Create(new ChatOptions()), new RecordingStatusDisplay(), NullLogger<GameController>.Instance);

        await controller.PlayAsync("game1", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(engines, Is.Empty);
            Assert.That(lichess.PlayedMoves, Is.EqualTo([new ChessMove("e2e4"), new ChessMove("g1f3")]));
            Assert.That(replacement.Result?.Result, Is.EqualTo("1-0"));
        });
    }

    [Test]
    public async Task StartsPonderingWhenRestoredGameIsWaitingForOpponent()
    {
        var state = CreateState(["e2e4"], 298_000, 300_000);
        var lichess = new FakeLichessClient([
            CreateFullGame(state: state),
            new GameStateEvent(CreateState(["e2e4"], 298_000, 300_000, "draw"))
        ]);
        var engine = new FakeEngine([]);
        var controller = CreateController(lichess, engine);

        await controller.PlayAsync("restored-game", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(engine.Positions, Has.Count.EqualTo(1));
            Assert.That(engine.Positions[0], Is.EqualTo([new ChessMove("e2e4")]));
            Assert.That(engine.PonderCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AbortsWhenOpponentDoesNotMakeFirstMove()
    {
        var lichess = new FakeLichessClient([CreateFullGame(whiteId: "opponent", blackId: "alarm-bot")]) { FinishAfterAbort = true };
        var controller = CreateController(lichess, new FakeEngine([]), 1);

        var completion = await controller.PlayAsync("game", CreateAccount(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(lichess.AbortedGames, Is.EqualTo(["game"]));
            Assert.That(completion.OpponentFirstMoveTimeoutSeconds, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task AbortsWhenBlackOpponentDoesNotReplyToOpeningMove()
    {
        var lichess = new FakeLichessClient([CreateFullGame()]) { FinishAfterAbort = true };
        var controller = CreateController(lichess, new FakeEngine([new ChessMove("e2e4")]), 1);

        var completion = await controller.PlayAsync("game", CreateAccount(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(lichess.PlayedMoves, Is.EqualTo([new ChessMove("e2e4")]));
            Assert.That(lichess.AbortedGames, Is.EqualTo(["game"]));
            Assert.That(completion.OpponentFirstMoveTimeoutSeconds, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task RequiresTwoRequestsAndExplicitConfirmationBeforeResigningActiveGame()
    {
        var lichess = new FakeLichessClient([CreateFullGame()]) { WaitAfterEvents = true };
        var controller = CreateController(lichess, new FakeEngine([new ChessMove("e2e4")]));
        using var cancellation = new CancellationTokenSource();
        var game = controller.PlayAsync("game", CreateAccount(), cancellation.Token);

        var firstRequest = await controller.RequestResignationAsync(CancellationToken.None);
        var secondRequest = await controller.RequestResignationAsync(CancellationToken.None);
        var repeatedRequest = await controller.RequestResignationAsync(CancellationToken.None);
        Assert.That(lichess.ResignedGames, Is.Empty);
        var confirmation = await controller.ConfirmResignationAsync(true, CancellationToken.None);
        await cancellation.CancelAsync();

        Assert.Multiple(() =>
        {
            Assert.That(firstRequest, Is.EqualTo(ResignationRequestResult.ConfirmationRequested));
            Assert.That(secondRequest, Is.EqualTo(ResignationRequestResult.FinalConfirmationRequested));
            Assert.That(repeatedRequest, Is.EqualTo(ResignationRequestResult.FinalConfirmationRequested));
            Assert.That(confirmation, Is.EqualTo(ResignationRequestResult.Resigned));
            Assert.That(lichess.ResignedGames, Is.EqualTo(["game"]));
        });

        await Assert.CatchAsync<OperationCanceledException>(async () => await game);
    }

    [Test]
    public async Task CancellingResignationRequiresStartingTheConfirmationSequenceAgain()
    {
        var lichess = new FakeLichessClient([CreateFullGame()]) { WaitAfterEvents = true };
        var controller = CreateController(lichess, new FakeEngine([new ChessMove("e2e4")]));
        using var cancellation = new CancellationTokenSource();
        var game = controller.PlayAsync("game", CreateAccount(), cancellation.Token);
        await controller.RequestResignationAsync(CancellationToken.None);
        await controller.RequestResignationAsync(CancellationToken.None);
        var cancelled = await controller.ConfirmResignationAsync(false, CancellationToken.None);
        var confirmationAfterCancellation = await controller.ConfirmResignationAsync(true, CancellationToken.None);
        var nextRequest = await controller.RequestResignationAsync(CancellationToken.None);
        var prematureConfirmation = await controller.ConfirmResignationAsync(true, CancellationToken.None);
        await cancellation.CancelAsync();

        Assert.Multiple(() =>
        {
            Assert.That(cancelled, Is.EqualTo(ResignationRequestResult.Cancelled));
            Assert.That(confirmationAfterCancellation, Is.EqualTo(ResignationRequestResult.Cancelled));
            Assert.That(nextRequest, Is.EqualTo(ResignationRequestResult.ConfirmationRequested));
            Assert.That(prematureConfirmation, Is.EqualTo(ResignationRequestResult.Cancelled));
            Assert.That(lichess.ResignedGames, Is.Empty);
        });

        await Assert.CatchAsync<OperationCanceledException>(async () => await game);
    }

    [Test]
    public async Task PlaysChess960ThroughUciWithCastlingPonderingAndExperienceOptions()
    {
        const string fen = "5kr1/pppppppp/8/8/8/8/PPPPPPPP/5KR1 b Gg - 0 1";
        var game = CreateFullGame(initialFen: fen, state: CreateState(["f8g8"], 300_000, 299_000)) with
        {
            Variant = "chess960",
            Speed = "blitz",
            BlackRating = 2050
        };
        var lichess = new FakeLichessClient([game, new GameStateEvent(CreateState(["f8g8", "f1g1"], 300_000, 299_000))])
        {
            ReconnectedEvents =
            [
                game with { State = CreateState(["f8g8", "f1g1", "g8h8"], 300_000, 298_000) },
                new GameStateEvent(CreateState(["f8g8", "f1g1", "g8h8", "a2a3"], 299_000, 298_000, "resign", ChessColor.White))
            ]
        };
        var settings = new UciTestSettings
        {
            Options = ["option name UCI_Chess960 type check default false", "option name Alarm Game Ratings type string default 0 0", "option name Alarm Game Result type string default <empty>"],
            BestMoves = ["bestmove f1g1 ponder g8h8", "bestmove a2a3"]
        };
        await using var process = new EngineProcess(uci: settings);
        var engine = process.CreateEngine(new EngineOptions { Path = process.ExecutablePath, Protocol = EngineProtocol.Uci, Ponder = true });
        var account = CreateAccount() with { Ratings = [new LichessRating("blitz", 1500), new LichessRating("chess960", 2000)] };
        var display = new RecordingStatusDisplay();
        var controller = CreateController(lichess, engine, statusDisplay: display);

        await controller.PlayAsync("game", account, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(lichess.StreamCount, Is.EqualTo(2));
            Assert.That(lichess.PlayedMoves.Select(move => move.Value), Is.EqualTo(new[] { "f1g1", "a2a3" }));
            Assert.That(process.Commands.Take(6), Is.EqualTo(new[] { "uci", "isready", "setoption name UCI_Chess960 value true", "ucinewgame", "setoption name Alarm Game Ratings value 2000 2050", "isready" }));
            Assert.That(process.Commands.Where(command => command.StartsWith("position ", StringComparison.Ordinal)), Is.EqualTo(new[] { $"position fen {fen} moves f8g8", $"position fen {fen} moves f8g8 f1g1 g8h8" }));
            Assert.That(process.Commands, Does.Contain("ponderhit").And.Contain("setoption name Alarm Game Result value 1-0"));
            Assert.That(display.Games[0].ActiveColor, Is.EqualTo(ChessColor.White));
            Assert.That(display.Games[0].WhiteRating, Is.EqualTo(2000));
            Assert.That(display.Games[0].LastMove, Is.EqualTo("1. ...f8g8"));
        });
    }

    [Test]
    public async Task RejectsNonStandardStartingPosition()
    {
        var lichess = new FakeLichessClient([CreateFullGame(initialFen: "8/8/8/8/8/8/8/8 w - - 0 1")]);
        var controller = CreateController(lichess, new FakeEngine([]));

        await Assert.ThrowsAsync<NotSupportedException>(() => controller.PlayAsync("game", CreateAccount(), CancellationToken.None));
    }

    [Test]
    public async Task RejectsGameThatDoesNotContainBotAccount()
    {
        var lichess = new FakeLichessClient([CreateFullGame(whiteId: "other-white", blackId: "other-black")]);
        var controller = CreateController(lichess, new FakeEngine([]));

        await Assert.ThrowsAsync<InvalidDataException>(() => controller.PlayAsync("game", CreateAccount(), CancellationToken.None));
    }

    [Test]
    public async Task ReportsDrawAndDoesNotFailWhenPgnExportFails()
    {
        var lichess = new FakeLichessClient([CreateFullGame(state: CreateState([], 1_000, 1_000, "draw"))]) { PgnException = new HttpRequestException("export failed") };
        var engine = new FakeEngine([]);
        var controller = CreateController(lichess, engine);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(engine.Result?.Result, Is.EqualTo("1/2-1/2"));
            Assert.That(engine.Stopped, Is.True);
        });
    }

    [Test]
    public async Task AppendsMultipleGamesToSinglePgnFile()
    {
        var lichess = new FakeLichessClient([CreateFullGame(state: CreateState([], 1_000, 1_000, "draw"))]);
        var controller = CreateController(lichess, new FakeEngine([]));

        await controller.PlayAsync("game1", CreateAccount(), CancellationToken.None);
        await controller.PlayAsync("game2", CreateAccount(), CancellationToken.None);

        var entry = $"[Result \"1-0\"]{Environment.NewLine}{Environment.NewLine}";
        Assert.That(File.ReadAllText(pgnPath), Is.EqualTo($"{entry}{entry}"));
    }

    [Test]
    public async Task StopsMoveCalculationWhenAccountStreamReportsGameFinished()
    {
        var events = new GameStreamEvent[]
        {
            CreateFullGame(state: CreateState([], 300_000, 300_000)),
            new GameStateEvent(CreateState([], 299_000, 300_000, "draw"))
        };
        var engine = new CancelableEngine();
        var controller = CreateController(new FakeLichessClient(events), engine);
        var playing = controller.PlayAsync("game", CreateAccount(), CancellationToken.None);
        await engine.Thinking.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var notified = controller.NotifyGameFinished("game");
        await playing.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(notified, Is.True);
            Assert.That(engine.Result?.Result, Is.EqualTo("1/2-1/2"));
            Assert.That(engine.Stopped, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReleasesGameAfterAccountFinishWhenGameStreamDoesNotProvideFinalState(bool streamEnds)
    {
        var lichess = new FakeLichessClient([CreateFullGame(whiteId: "opponent", blackId: "alarm-bot")]) { WaitAfterEvents = streamEnds is false };
        var engine = new FakeEngine([]);
        var controller = CreateController(lichess, engine, abortIfNoMoveSeconds: 0, gameFinishWaitTimeoutSeconds: 1);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var playing = controller.PlayAsync("game", CreateAccount(), cancellation.Token);

        Assert.That(controller.NotifyGameFinished("game"), Is.True);
        await playing.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Multiple(() =>
        {
            Assert.That(controller.NotifyGameFinished("game"), Is.False);
            Assert.That(lichess.ResignedGames, Is.Empty);
            Assert.That(engine.Result, Is.Null);
            Assert.That(engine.Disposed, Is.True);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task KeepsGameActiveUntilAccountFinishWhenEngineReturnsInvalidSearchData(bool failsWhileSettingPosition)
    {
        var lichess = new FakeLichessClient([CreateFullGame()]) { WaitAfterEvents = true };
        var engine = new FakeEngine([])
        {
            MoveException = failsWhileSettingPosition ? null : new InvalidDataException("Invalid engine move"),
            PositionException = failsWhileSettingPosition ? new InvalidDataException("Unexpected engine search response") : null
        };
        var controller = CreateController(lichess, engine);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var playing = controller.PlayAsync("game", CreateAccount(), cancellation.Token);

        Assert.That(playing.IsCompleted, Is.False);
        Assert.That(lichess.StreamCount, Is.EqualTo(2));
        Assert.That(controller.NotifyGameFinished("game"), Is.True);
        await playing.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(lichess.ResignedGames, Is.Empty);
            Assert.That(lichess.PlayedMoves, Is.Empty);
            Assert.That(engine.Disposed, Is.True);
        });
    }

    [Test]
    public async Task IgnoresEventsUntilGameMetadataArrives()
    {
        var events = new GameStreamEvent[] { new GameStateEvent(CreateState([], 1_000, 1_000)), new UnknownGameEvent("chatLine"), CreateFullGame(state: CreateState([], 1_000, 1_000, "resign", ChessColor.Black)) };
        var engine = new FakeEngine([]);
        var controller = CreateController(new FakeLichessClient(events), engine);

        await controller.PlayAsync("game", CreateAccount(), CancellationToken.None);

        Assert.That(engine.Result?.Result, Is.EqualTo("0-1"));
    }

    private GameController CreateController(ILichessClient lichess, IChessEngine engine, int abortIfNoMoveSeconds = 60, RecordingStatusDisplay? statusDisplay = null, int gameFinishWaitTimeoutSeconds = 30)
    {
        return new GameController(lichess, new FakeEngineFactory(engine), Options.Create(new GamesOptions { PgnPath = pgnPath, AbortIfNoMoveSeconds = abortIfNoMoveSeconds, GameFinishWaitTimeoutSeconds = gameFinishWaitTimeoutSeconds }), Options.Create(new ChatOptions { StartMessage = "Good luck!", EndMessage = "Good game!" }), statusDisplay ?? new RecordingStatusDisplay(), NullLogger<GameController>.Instance);
    }

    private static LichessAccount CreateAccount() => new("alarm-bot", "AlarmBot");

    private static GameStreamEvent[] CreateWhiteGame() =>
    [
        CreateFullGame(state: CreateState([], 300_000, 300_000)),
        new GameStateEvent(CreateState(["e2e4", "e7e5"], 298_000, 299_000)),
        new GameStateEvent(CreateState(["e2e4", "e7e5", "g1f3", "b8c6"], 296_000, 297_000, "mate", ChessColor.White))
    ];

    private static GameStreamEvent[] CreateBlackGame() =>
    [
        CreateFullGame(whiteId: "opponent", blackId: "alarm-bot", state: CreateState(["e2e4"], 299_000, 300_000)),
        new GameStateEvent(CreateState(["e2e4", "e7e5"], 299_000, 298_000, "resign", ChessColor.Black))
    ];

    private static GameFullEvent CreateFullGame(string initialFen = "startpos", string whiteId = "alarm-bot", string blackId = "opponent", GameState? state = null) => new("game", whiteId, "White", blackId, "Black", initialFen, 300, 3, state ?? CreateState([], 300_000, 300_000));

    private static GameState CreateState(string[] moves, int whiteTime, int blackTime, string status = "started", ChessColor? winner = null) => new([.. moves.Select(value => new ChessMove(value))], whiteTime, blackTime, status, winner);

    private sealed class FakeLichessClient(IReadOnlyList<GameStreamEvent> events) : ILichessClient
    {
        public HttpRequestException? MoveException { get; init; }
        public int StreamCount { get; private set; }
        public int MoveAttempts { get; private set; }
        public int RejectedMoveCount { get; init; } = 1;
        public IReadOnlyList<GameStreamEvent>? ReconnectedEvents { get; init; }
        public Exception? PgnException { get; init; }
        public List<ChessMove> PlayedMoves { get; } = [];
        public List<string> ChatMessages { get; } = [];
        public List<string> AbortedGames { get; } = [];
        public List<string> ResignedGames { get; } = [];
        public bool WaitAfterEvents { get; init; }
        public bool FinishAfterAbort { get; init; }
        private readonly TaskCompletionSource aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LichessAccount> GetAccountAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public IAsyncEnumerable<AccountEvent> StreamAccountEventsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AcceptChallengeAsync(string challengeId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeclineChallengeAsync(string challengeId, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SendChatMessageAsync(string gameId, string message, CancellationToken cancellationToken)
        {
            ChatMessages.Add(message);

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<GameStreamEvent> StreamGameAsync(string gameId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            StreamCount++;

            foreach (var streamEvent in StreamCount is 1 ? events : ReconnectedEvents ?? events)
            {
                yield return streamEvent;
            }

            if (FinishAfterAbort)
            {
                await aborted.Task.WaitAsync(cancellationToken);
                yield return new GameStateEvent(CreateState([], 300_000, 300_000, "aborted"));
            }

            if (WaitAfterEvents)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            await Task.CompletedTask;
        }

        public Task PlayMoveAsync(string gameId, ChessMove move, CancellationToken cancellationToken)
        {
            MoveAttempts++;

            if (MoveAttempts <= RejectedMoveCount && MoveException is not null)
            {
                return Task.FromException(MoveException);
            }

            PlayedMoves.Add(move);

            return Task.CompletedTask;
        }

        public Task AbortGameAsync(string gameId, CancellationToken cancellationToken)
        {
            AbortedGames.Add(gameId);
            aborted.TrySetResult();

            return Task.CompletedTask;
        }

        public Task ResignGameAsync(string gameId, CancellationToken cancellationToken)
        {
            ResignedGames.Add(gameId);

            return Task.CompletedTask;
        }

        public Task<string> ExportPgnAsync(string gameId, CancellationToken cancellationToken) => PgnException is null ? Task.FromResult("[Result \"1-0\"]") : Task.FromException<string>(PgnException);
        public Task<IReadOnlyList<OnlineBot>> GetOnlineBotsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> CreateChallengeAsync(string username, BotChallengeRequest challenge, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CancelChallengeAsync(string challengeId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeEngineFactory(IChessEngine engine) : IChessEngineFactory
    {
        public IChessEngine Create() => engine;
    }

    private sealed class SequenceEngineFactory(Queue<IChessEngine> engines) : IChessEngineFactory
    {
        public IChessEngine Create() => engines.Dequeue();
    }

    private sealed class StoppedEngine : IChessEngine
    {
        public bool IsRunning { get; private set; }

        public event Action<EngineAnalysis>? AnalysisUpdated { add { } remove { } }
        public event Action<EngineSearchStatus>? SearchStatusUpdated { add { } remove { } }
        public event Action<string>? HintUpdated { add { } remove { } }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetPositionAsync(IReadOnlyList<ChessMove> position, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartPonderingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ChessMove> GetMoveAsync(ChessColor engineColor, ChessClock clock, CancellationToken cancellationToken)
        {
            IsRunning = false;
            return Task.FromException<ChessMove>(new InvalidOperationException("Engine exited with code 1."));
        }

        public Task SendResultAsync(GameResult result, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingStatusDisplay(bool formatGame = true) : IStatusDisplay
    {
        private readonly GameStatusFormatter gameFormatter = new();
        public List<GameStatus> Games { get; } = [];

        public void UpdateClock(GameClockStatus? clock) { }

        public void ShowHeader(StatusHeader header)
        {
        }

        public void ShowGame(GameStatus game)
        {
            Games.Add(formatGame ? gameFormatter.Format(game) : game);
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

    private sealed class FakeEngine(Queue<ChessMove> moves) : IChessEngine
    {
        public FakeEngine(IEnumerable<ChessMove> moves) : this(new Queue<ChessMove>(moves))
        {
        }

        public List<IReadOnlyList<ChessMove>> Positions { get; } = [];
        public GameResult? Result { get; private set; }
        public bool Stopped { get; private set; }
        public bool Disposed { get; private set; }
        public Exception? MoveException { get; init; }
        public Exception? PositionException { get; init; }
        public int PonderCount { get; private set; }
        public (int Engine, int Opponent)? Ratings { get; private set; }
        public bool IsRunning => Stopped is false;

        public event Action<EngineAnalysis>? AnalysisUpdated
        {
            add { }
            remove { }
        }
        public event Action<EngineSearchStatus>? SearchStatusUpdated
        {
            add { }
            remove { }
        }

        public event Action<string>? HintUpdated
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken)
        {
            Ratings = (engineRating, opponentRating);

            return Task.CompletedTask;
        }

        public Task SetPositionAsync(IReadOnlyList<ChessMove> position, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken)
        {
            if (PositionException is not null)
            {
                return Task.FromException(PositionException);
            }

            Positions.Add([.. position]);

            return Task.CompletedTask;
        }

        public Task StartPonderingAsync(CancellationToken cancellationToken)
        {
            PonderCount++;
            return Task.CompletedTask;
        }

        public Task<ChessMove> GetMoveAsync(ChessColor engineColor, ChessClock clock, CancellationToken cancellationToken) => MoveException is null ? Task.FromResult(moves.Dequeue()) : Task.FromException<ChessMove>(MoveException);

        public Task SendResultAsync(GameResult result, CancellationToken cancellationToken)
        {
            Result = result;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class CancelableEngine : IChessEngine
    {
        public TaskCompletionSource Thinking { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public GameResult? Result { get; private set; }
        public bool Stopped { get; private set; }
        public bool IsRunning => Stopped is false;

        public event Action<EngineAnalysis>? AnalysisUpdated
        {
            add { }
            remove { }
        }
        public event Action<EngineSearchStatus>? SearchStatusUpdated
        {
            add { }
            remove { }
        }
        public event Action<string>? HintUpdated
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SetPositionAsync(IReadOnlyList<ChessMove> position, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartPonderingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<ChessMove> GetMoveAsync(ChessColor engineColor, ChessClock clock, CancellationToken cancellationToken)
        {
            Thinking.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            throw new InvalidOperationException();
        }

        public Task SendResultAsync(GameResult result, CancellationToken cancellationToken)
        {
            Result = result;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped = true;

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
