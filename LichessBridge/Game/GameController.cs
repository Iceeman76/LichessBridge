using DotNetLab.LichessBridge.Diagnostics;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Engine;
using DotNetLab.LichessBridge.Lichess;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Game;

public interface IGameController
{
    Task<GameCompletion> PlayAsync(string gameId, LichessAccount account, CancellationToken cancellationToken);
    bool NotifyGameFinished(string gameId);
    Task<ResignationRequestResult> RequestResignationAsync(CancellationToken cancellationToken);
    Task<ResignationRequestResult> ConfirmResignationAsync(bool confirmed, CancellationToken cancellationToken);
}

public sealed record GameCompletion(int? OpponentFirstMoveTimeoutSeconds = null);

public enum ResignationRequestResult
{
    NoActiveGame,
    ConfirmationRequested,
    FinalConfirmationRequested,
    Cancelled,
    Resigned,
    Failed
}

public sealed class GameController(ILichessClient lichess, IChessEngineFactory engineFactory, IOptions<GamesOptions> gamesOptions, IOptions<ChatOptions> chatOptions, IStatusDisplay statusDisplay, ILogger<GameController> logger, NetworkStatus? networkStatus = null) : IGameController
{
    private const int MaximumEngineRestarts = 3;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> finishSignals = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim pgnFileLock = new(1, 1);
    private readonly HashSet<string> savedPgnGames = new(StringComparer.OrdinalIgnoreCase);
    private int resignationConfirmationRequested;

    public async Task<GameCompletion> PlayAsync(string gameId, LichessAccount account, CancellationToken cancellationToken)
    {
        using var finishSignal = new CancellationTokenSource();

        if (finishSignals.TryAdd(gameId, finishSignal) is false)
        {
            throw new InvalidOperationException($"Game '{gameId}' is already active.");
        }

        try
        {
            return await PlayGameAsync(gameId, account, finishSignal.Token, cancellationToken);
        }
        finally
        {
            statusDisplay.UpdateClock(null);
            finishSignals.TryRemove(gameId, out _);
            Interlocked.Exchange(ref resignationConfirmationRequested, 0);
        }
    }

    public Task<ResignationRequestResult> RequestResignationAsync(CancellationToken cancellationToken)
    {
        var gameId = finishSignals.Keys.FirstOrDefault();

        if (gameId is null)
        {
            Interlocked.Exchange(ref resignationConfirmationRequested, 0);

            return Task.FromResult(ResignationRequestResult.NoActiveGame);
        }

        if (Interlocked.CompareExchange(ref resignationConfirmationRequested, 1, 0) is 0)
        {
            return Task.FromResult(ResignationRequestResult.ConfirmationRequested);
        }

        Interlocked.Exchange(ref resignationConfirmationRequested, 2);

        return Task.FromResult(ResignationRequestResult.FinalConfirmationRequested);
    }

    public async Task<ResignationRequestResult> ConfirmResignationAsync(bool confirmed, CancellationToken cancellationToken)
    {
        var confirmationStage = Interlocked.Exchange(ref resignationConfirmationRequested, 0);

        if (confirmed is false || confirmationStage is not 2)
        {
            return ResignationRequestResult.Cancelled;
        }

        var gameId = finishSignals.Keys.FirstOrDefault();

        if (gameId is null)
        {
            return ResignationRequestResult.NoActiveGame;
        }

        try
        {
            await lichess.ResignGameAsync(gameId, cancellationToken);
            logger.LogInformation("Resigned game by console request [GameId: {GameId}]", gameId);

            return ResignationRequestResult.Resigned;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not resign game [GameId: {GameId}]", gameId);

            return ResignationRequestResult.Failed;
        }
    }

    public bool NotifyGameFinished(string gameId)
    {
        var notified = false;
        if (finishSignals.TryGetValue(gameId, out var finishSignal))
        {
            try
            {
                finishSignal.Cancel();
                notified = true;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        // Do not block the authoritative account event stream on network/file I/O.
        // SavePgnAsync handles and logs its own non-cancellation failures.
        _ = SavePgnAsync(gameId, CancellationToken.None);

        return notified;
    }

    private async Task<GameCompletion> PlayGameAsync(string gameId, LichessAccount account, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        var session = new GameSession();
        var restartCount = 0;
        using var gameCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var finishedRegistration = gameFinishedToken.Register(() => gameCancellation.CancelAfter(TimeSpan.FromSeconds(gamesOptions.Value.GameFinishWaitTimeoutSeconds)));

        while (session.Result is null)
        {
            await using var engine = engineFactory.Create();
            engine.AnalysisUpdated += statusDisplay.ShowAnalysis;
            engine.SearchStatusUpdated += statusDisplay.ShowSearchStatus;
            engine.HintUpdated += statusDisplay.ShowHint;

            try
            {
                await engine.StartAsync(gameCancellation.Token);

                if (restartCount > 0)
                {
                    logger.LogInformation("Chess engine restarted successfully on attempt {Attempt}; resuming game against {Opponent} [GameId: {GameId}]", restartCount, session.OpponentName, gameId);
                }

                await ProcessGameStreamAsync(gameId, account, engine, session, gameFinishedToken, gameCancellation.Token);

                if (session.Result is not null)
                {
                    await CompleteGameAsync(gameId, session.OpponentName, engine, session.Result, gameCancellation.Token);
                }

                return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
            }
            catch (OperationCanceledException) when (gameCancellation.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
            {
                logger.LogWarning("Stopped waiting for the final game state after account gameFinish [GameId: {GameId}]", gameId);

                return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
            }
            catch (Exception exception) when (gameFinishedToken.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
            {
                logger.LogDebug(exception, "Game finished while processing the final game state [GameId: {GameId}]", gameId);

                return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException && engine.IsRunning is false && restartCount < MaximumEngineRestarts)
            {
                restartCount++;
                session.LastActedPly = -1;
                session.LastPonderedPly = -1;
                statusDisplay.ShowAnalysis(null);
                statusDisplay.ShowSearchStatus(null);
                statusDisplay.ShowHint(null);
                var delay = TimeSpan.FromSeconds(Math.Pow(2, restartCount - 1));
                logger.LogWarning(exception, "Chess engine stopped during game against {Opponent}; restart {Attempt}/{Maximum} in {Delay} [GameId: {GameId}]", session.OpponentName, restartCount, MaximumEngineRestarts, delay, gameId);
                statusDisplay.Show($"Engine stopped. Restarting ({restartCount}/{MaximumEngineRestarts})...");
                await DelayRecoveryAsync(delay, gameFinishedToken, cancellationToken);
            }
            catch (HttpRequestException exception) when (IsTransientLichessFailure(exception))
            {
                if (gameFinishedToken.IsCancellationRequested)
                {
                    logger.LogDebug("Game against {Opponent} finished while recovering from a transient Lichess failure [GameId: {GameId}]", session.OpponentName, gameId);
                    return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
                }

                session.TransientFailureCount++;
                session.LastActedPly = -1;
                session.LastPonderedPly = -1;
                statusDisplay.ShowAnalysis(null);
                statusDisplay.ShowSearchStatus(null);
                statusDisplay.ShowHint(null);
                var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, session.TransientFailureCount - 1), 30));
                logger.LogWarning(exception, "Transient Lichess failure during game against {Opponent}; keeping the game active and reconnecting in {Delay} instead of resigning [GameId: {GameId}]", session.OpponentName, delay, gameId);
                statusDisplay.Show($"Lichess temporarily unavailable. Reconnecting in {delay.TotalSeconds:0}s...");
                await DelayRecoveryAsync(delay, gameFinishedToken, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not InvalidDataException and not NotSupportedException)
            {
                logger.LogError(exception, "Game against {Opponent} cannot continue locally; waiting for Lichess to finish the game [GameId: {GameId}]", session.OpponentName, gameId);
                statusDisplay.Show("Play interrupted. Waiting for Lichess to finish the game...");
                await WaitForGameEndAsync(gameId, session, gameFinishedToken, cancellationToken);
                return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
            }
        }

        return new GameCompletion(session.OpponentFirstMoveTimedOut ? gamesOptions.Value.AbortIfNoMoveSeconds : null);
    }

    private static async Task DelayRecoveryAsync(TimeSpan delay, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        using var recoveryCancellation = CancellationTokenSource.CreateLinkedTokenSource(gameFinishedToken, cancellationToken);
        try
        {
            await Task.Delay(delay, recoveryCancellation.Token);
        }
        catch (OperationCanceledException) when (gameFinishedToken.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
        {
        }
    }

    private async Task WaitForGameEndAsync(string gameId, GameSession session, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        session.FirstMoveDeadline = null;
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(gameFinishedToken, cancellationToken);

        try
        {
            while (session.Result is null && waitCancellation.IsCancellationRequested is false)
            {
                await using var events = lichess.StreamGameAsync(gameId, waitCancellation.Token).GetAsyncEnumerator(waitCancellation.Token);
                while (await ReadEventAsync(events, gameId, session, waitCancellation.Token) is { } streamEvent)
                {
                    if (GetGameState(streamEvent) is { IsFinished: true } finalState)
                    {
                        session.Result = CreateResult(finalState);
                        logger.LogInformation("Game against {Opponent} finished: {Result}. Reason: {Reason} [GameId: {GameId}]", session.OpponentName, session.Result.Result, session.Result.Reason, gameId);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (gameFinishedToken.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
        {
        }

        await SavePgnAsync(gameId, cancellationToken);
    }

    private async Task ProcessGameStreamAsync(string gameId, LichessAccount account, IChessEngine engine, GameSession session, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        while (session.Result is null && cancellationToken.IsCancellationRequested is false)
        {
            await ProcessConnectionAsync(gameId, account, engine, session, gameFinishedToken, cancellationToken);
        }
    }

    private async Task ProcessConnectionAsync(string gameId, LichessAccount account, IChessEngine engine, GameSession session, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        await using var events = lichess.StreamGameAsync(gameId, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (session.Result is null && cancellationToken.IsCancellationRequested is false)
        {
            var streamEvent = await ReadEventAsync(events, gameId, session, cancellationToken);

            if (streamEvent is null)
            {
                return;
            }

            await ProcessEventAsync(gameId, account, engine, session, streamEvent, gameFinishedToken, cancellationToken);

            if (session.RefreshAfterRejectedMove)
            {
                session.RefreshAfterRejectedMove = false;
                return;
            }
        }
    }

    private async Task<GameStreamEvent?> ReadEventAsync(IAsyncEnumerator<GameStreamEvent> events, string gameId, GameSession session, CancellationToken cancellationToken)
    {
        try
        {
            var moveNext = events.MoveNextAsync().AsTask();

            if (session.FirstMoveDeadline is { } deadline)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;

                if (remaining <= TimeSpan.Zero || ReferenceEquals(await Task.WhenAny(moveNext, Task.Delay(remaining, cancellationToken)), moveNext) is false)
                {
                    session.FirstMoveDeadline = null;
                    session.OpponentFirstMoveTimedOut = true;
                    logger.LogInformation("Aborting game against {Opponent} because the opponent did not make the first move within {Timeout} seconds [GameId: {GameId}]", session.OpponentName, gamesOptions.Value.AbortIfNoMoveSeconds, gameId);
                    statusDisplay.Show("Opponent did not move; aborting game...");
                    await lichess.AbortGameAsync(gameId, cancellationToken);
                }
            }

            if (await moveNext is false)
            {
                throw new EndOfStreamException("Lichess game stream ended before the game finished.");
            }

            session.ReconnectDelay = TimeSpan.FromSeconds(1);

            return events.Current;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Game stream against {Opponent} disconnected; reconnecting in {Delay} [GameId: {GameId}]", session.OpponentName, session.ReconnectDelay, gameId);
            await Task.Delay(session.ReconnectDelay, cancellationToken);
            session.ReconnectDelay = TimeSpan.FromSeconds(Math.Min(session.ReconnectDelay.TotalSeconds * 2, 30));

            return null;
        }
    }

    private async Task ProcessEventAsync(string gameId, LichessAccount account, IChessEngine engine, GameSession session, GameStreamEvent streamEvent, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        session.TransientFailureCount = 0;

        if (streamEvent is GameFullEvent game)
        {
            var startingPosition = GetStartingPosition(game);
            engine.ConfigureGame(startingPosition);
            session.StartingPosition = startingPosition;
            UpdateConsoleClock(gameId, GetBotColor(game, account.Id), startingPosition, game.State, streamEvent.ReceivedTimestamp);
            StartGame(gameId, account, session, game);

            if (game.IsChess960 || game.WhiteRating is not null || game.BlackRating is not null)
            {
                var enginePlaysWhite = GetBotColor(game, account.Id) == ChessColor.White;
                var engineRating = enginePlaysWhite ? game.WhiteRating : game.BlackRating;
                var opponentRating = enginePlaysWhite ? game.BlackRating : game.WhiteRating;
                var accountRating = game.IsChess960 ? FindAccountRating(game, account) : null;
                await engine.SetRatingsAsync(engineRating ?? accountRating ?? 0, opponentRating ?? 0, cancellationToken);
            }

            await SendChatMessageAsync(gameId, chatOptions.Value.StartMessage, session.StartMessageSent, cancellationToken);
            session.StartMessageSent = true;
        }

        if (session.Game is null)
        {
            return;
        }

        var gameState = GetGameState(streamEvent);

        if (gameState is null)
        {
            return;
        }

        var botColor = GetBotColor(session.Game, account.Id);

        if (streamEvent is not GameFullEvent)
        {
            UpdateConsoleClock(gameId, botColor, session.StartingPosition, gameState, streamEvent.ReceivedTimestamp);
        }

        foreach (var measurement in session.ClockTracker.Observe(gameState))
        {
            networkStatus?.RecordClockCost(measurement.ConsumedMilliseconds);
            logger.LogDebug("ServerClock GameId={GameId} Ply={Ply} Move={Move} CorrelationId={CorrelationId} UpdateUtc={UpdateUtc:O} ObservedPly={ObservedPly} ServerConsumedMs={ServerConsumedMs} BeforeMs={BeforeMs} AfterMs={AfterMs} IncrementMs={IncrementMs} WhiteMs={WhiteMs} BlackMs={BlackMs} WhiteIncrementMs={WhiteIncrementMs} BlackIncrementMs={BlackIncrementMs}", gameId, measurement.Ply, measurement.Move, measurement.CorrelationId, streamEvent.ReceivedUtc, measurement.ObservedPly, measurement.ConsumedMilliseconds, measurement.BeforeMilliseconds, measurement.AfterMilliseconds, measurement.IncrementMilliseconds, gameState.WhiteTimeMilliseconds, gameState.BlackTimeMilliseconds, gameState.WhiteIncrementMilliseconds ?? session.Game.IncrementSeconds * 1000, gameState.BlackIncrementMilliseconds ?? session.Game.IncrementSeconds * 1000);
        }

        if (HasOpponentMoved(session.StartingPosition, gameState.Moves, botColor))
        {
            session.FirstMoveDeadline = null;
        }

        LogNewMoves(gameState.Moves, session.LastSeenPly, botColor, session.StartingPosition);
        session.LastSeenPly = Math.Max(session.LastSeenPly, gameState.Moves.Count);
        statusDisplay.ShowGame(CreateGameStatus(session.Game, gameState, account, botColor, session.StartingPosition));

        if (gameState.IsFinished)
        {
            session.Result = CreateResult(gameState);
            statusDisplay.Show($"Game finished: {session.Result.Result} ({session.Result.Reason})");

            return;
        }

        try
        {
            await PlayMoveIfRequiredAsync(gameId, account, engine, session, gameState, botColor, streamEvent, gameFinishedToken, cancellationToken);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException("The chess engine returned invalid search data.", exception);
        }
    }

    private void UpdateConsoleClock(string gameId, ChessColor botColor, ChessStartingPosition startingPosition, GameState state, long receivedTimestamp)
    {
        var activeColor = state.IsFinished ? (ChessColor?)null : startingPosition.TurnAtPly(state.Moves.Count);
        statusDisplay.UpdateClock(new GameClockStatus(gameId, botColor, new ChessClock(state.WhiteTimeMilliseconds, state.BlackTimeMilliseconds), activeColor, state.IsFinished) { ReceivedAgo = Stopwatch.GetElapsedTime(receivedTimestamp) });
    }

    private void StartGame(string gameId, LichessAccount account, GameSession session, GameFullEvent game)
    {
        session.Game = game;
        var botColor = GetBotColor(game, account.Id);
        var opponent = botColor == ChessColor.White ? game.BlackName : game.WhiteName;
        session.OpponentName = opponent;
        logger.LogInformation("Game against {Opponent} started: {Bot} plays {Color} [GameId: {GameId}]", opponent, account.Username, botColor, gameId);
        statusDisplay.Show($"Starting game against {opponent}...");
    }

    private async Task PlayMoveIfRequiredAsync(string gameId, LichessAccount account, IChessEngine engine, GameSession session, GameState gameState, ChessColor botColor, GameStreamEvent streamEvent, CancellationToken gameFinishedToken, CancellationToken cancellationToken)
    {
        var game = session.Game ?? throw new InvalidOperationException("The game metadata has not been loaded.");
        var botToMove = session.StartingPosition.TurnAtPly(gameState.Moves.Count) == botColor;

        if (botToMove is false)
        {
            var opponent = botColor == ChessColor.White ? game.BlackName : game.WhiteName;
            StartOpponentFirstMoveTimeout(session, gameState.Moves, botColor);
            statusDisplay.Show($"Waiting for {opponent}...");

            if (session.LastPonderedPly != gameState.Moves.Count)
            {
                await engine.SetPositionAsync(gameState.Moves, game.InitialSeconds, game.IncrementSeconds, cancellationToken);
                await engine.StartPonderingAsync(new ChessClock(gameState.WhiteTimeMilliseconds, gameState.BlackTimeMilliseconds), cancellationToken);
                session.LastPonderedPly = gameState.Moves.Count;
            }

            return;
        }

        if (session.LastActedPly == gameState.Moves.Count)
        {
            if (session.RejectedMovePly == gameState.Moves.Count)
            {
                return;
            }

            var opponent = botColor == ChessColor.White ? game.BlackName : game.WhiteName;
            StartOpponentFirstMoveTimeout(session, gameState.Moves, botColor);
            statusDisplay.Show($"Waiting for {opponent}...");

            return;
        }

        using var timing = new MoveTiming(gameId, gameState.Moves.Count + 1, streamEvent.ReceivedTimestamp, streamEvent.ReceivedUtc);
        timing.Activate();
        session.LastActedPly = gameState.Moves.Count;
        statusDisplay.ShowHint(null);
        statusDisplay.ShowSearchStatus(null);
        statusDisplay.Show("Thinking...");
        using var moveCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, gameFinishedToken);
        ChessMove? playedMove = null;
        var whiteIncrement = gameState.WhiteIncrementMilliseconds ?? game.IncrementSeconds * 1000;
        var blackIncrement = gameState.BlackIncrementMilliseconds ?? game.IncrementSeconds * 1000;
        try
        {
            timing.PositionStarted = Stopwatch.GetTimestamp();
            await engine.SetPositionAsync(gameState.Moves, game.InitialSeconds, game.IncrementSeconds, moveCancellation.Token);
            timing.PositionCompleted = Stopwatch.GetTimestamp();
            var clock = new ChessClock(gameState.WhiteTimeMilliseconds, gameState.BlackTimeMilliseconds);
            var move = await engine.GetMoveAsync(botColor, clock, moveCancellation.Token);
            timing.ControllerReceived = Stopwatch.GetTimestamp();
            timing.ControllerUtc = DateTimeOffset.UtcNow;
            playedMove = move;
            session.ClockTracker.Track(gameState, botColor, move, botColor is ChessColor.White ? whiteIncrement : blackIncrement, timing.CorrelationId);
            timing.HttpStarted = Stopwatch.GetTimestamp();
            await lichess.PlayMoveAsync(gameId, move, moveCancellation.Token);
            timing.Completed = Stopwatch.GetTimestamp();
            timing.CompletedUtc = DateTimeOffset.UtcNow;
            session.RejectedMovePly = null;
            logger.LogInformation("Game against {Opponent}: {Engine} plays {Move} after {Elapsed} [GameId: {GameId}]", session.OpponentName, account.Username, move, Stopwatch.GetElapsedTime(timing.PositionCompleted, timing.ControllerReceived), gameId);
            StartOpponentFirstMoveTimeout(session, [.. gameState.Moves, move], botColor);
            var opponentName = botColor == ChessColor.White ? game.BlackName : game.WhiteName;
            statusDisplay.Show($"Waiting for {opponentName}...");
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.BadRequest && timing.HttpStarted is not 0 && timing.Completed is 0)
        {
            timing.Outcome = "http-rejected";
            session.ClockTracker.Discard(gameState.Moves.Count + 1);

            if (session.RejectedMovePly == gameState.Moves.Count)
            {
                logger.LogWarning(exception, "Lichess rejected {Move} again against {Opponent}; waiting for a game update [GameId: {GameId}]", playedMove, session.OpponentName, gameId);
                statusDisplay.Show("Move rejected again. Waiting for a game update...");

                return;
            }

            session.RejectedMovePly = gameState.Moves.Count;
            session.LastActedPly = -1;
            session.RefreshAfterRejectedMove = true;
            logger.LogDebug(exception, "Lichess rejected {Move} against {Opponent}; refreshing the game state [GameId: {GameId}]", playedMove, session.OpponentName, gameId);
            statusDisplay.Show("Move rejected. Refreshing the game state...");
        }
        catch (OperationCanceledException) when (gameFinishedToken.IsCancellationRequested && cancellationToken.IsCancellationRequested is false)
        {
            timing.Outcome = "cancelled-game-finished";
            logger.LogDebug("Stopped calculating a move because game against {Opponent} finished [GameId: {GameId}]", session.OpponentName, gameId);
        }
        catch (Exception exception)
        {
            timing.Outcome = exception is OperationCanceledException ? "cancelled" : "failed";

            throw;
        }
        finally
        {
            if (timing.Completed is 0)
            {
                timing.Completed = Stopwatch.GetTimestamp();
                timing.CompletedUtc = DateTimeOffset.UtcNow;
            }

            timing.Log(logger, playedMove, gameState.WhiteTimeMilliseconds, gameState.BlackTimeMilliseconds, whiteIncrement, blackIncrement);
        }
    }

    private async Task CompleteGameAsync(string gameId, string opponentName, IChessEngine engine, GameResult result, CancellationToken cancellationToken)
    {
        await ReportResultAsync(engine, result, cancellationToken);
        logger.LogInformation("Game against {Opponent} finished: {Result}. Reason: {Reason} [GameId: {GameId}]", opponentName, result.Result, result.Reason, gameId);
        await SendChatMessageAsync(gameId, chatOptions.Value.EndMessage, false, cancellationToken);
        await SavePgnAsync(gameId, cancellationToken);
        await engine.StopAsync(cancellationToken);
    }

    private async Task ReportResultAsync(IChessEngine engine, GameResult result, CancellationToken cancellationToken)
    {
        try
        {
            await engine.SendResultAsync(result, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not report game result to the engine");
        }
    }

    private async Task SavePgnAsync(string gameId, CancellationToken cancellationToken)
    {
        await pgnFileLock.WaitAsync(cancellationToken);
        try
        {
            if (savedPgnGames.Contains(gameId))
            {
                return;
            }

            try
            {
                var pgn = await lichess.ExportPgnAsync(gameId, cancellationToken);
                var path = Path.GetFullPath(gamesOptions.Value.PgnPath);
                var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("The PGN directory could not be determined.");
                Directory.CreateDirectory(directory);
                var entry = $"{pgn.TrimEnd()}{Environment.NewLine}{Environment.NewLine}";
                await File.AppendAllTextAsync(path, entry, cancellationToken);
                savedPgnGames.Add(gameId);
                logger.LogInformation("Appended game to PGN file {Path} [GameId: {GameId}]", path, gameId);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not save PGN for game [GameId: {GameId}]", gameId);
            }
        }
        finally
        {
            pgnFileLock.Release();
        }
    }

    private async Task SendChatMessageAsync(string gameId, string message, bool alreadySent, CancellationToken cancellationToken)
    {
        if (alreadySent || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        try
        {
            await lichess.SendChatMessageAsync(gameId, message, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not send chat message for game [GameId: {GameId}]", gameId);
        }
    }

    private void LogNewMoves(IReadOnlyList<ChessMove> moves, int firstPly, ChessColor botColor, ChessStartingPosition startingPosition)
    {
        for (var ply = firstPly; ply < moves.Count; ply++)
        {
            var color = startingPosition.TurnAtPly(ply);
            var player = color == botColor ? "Engine" : "Opponent";
            logger.LogInformation("{Player}: {Move}", player, moves[ply]);
        }
    }

    private static GameState? GetGameState(GameStreamEvent streamEvent) => streamEvent switch
    {
        GameFullEvent game => game.State,
        GameStateEvent update => update.State,
        _ => null
    };

    private static ChessColor GetBotColor(GameFullEvent game, string accountId)
    {
        if (string.Equals(game.WhiteId, accountId, StringComparison.OrdinalIgnoreCase))
        {
            return ChessColor.White;
        }

        if (string.Equals(game.BlackId, accountId, StringComparison.OrdinalIgnoreCase))
        {
            return ChessColor.Black;
        }

        throw new InvalidDataException($"Bot account '{accountId}' is not a player in game '{game.GameId}'.");
    }

    private void StartOpponentFirstMoveTimeout(GameSession session, IReadOnlyList<ChessMove> moves, ChessColor botColor)
    {
        if (gamesOptions.Value.AbortIfNoMoveSeconds == 0 || HasOpponentMoved(session.StartingPosition, moves, botColor))
        {
            return;
        }

        var opponentToMove = (session.StartingPosition.TurnAtPly(moves.Count) == botColor) is false;

        if (opponentToMove)
        {
            session.FirstMoveDeadline ??= DateTimeOffset.UtcNow.AddSeconds(gamesOptions.Value.AbortIfNoMoveSeconds);
        }
    }

    private static bool HasOpponentMoved(ChessStartingPosition position, IReadOnlyList<ChessMove> moves, ChessColor botColor) => moves.Count >= (position.FirstTurn == botColor ? 2 : 1);

    private static ChessStartingPosition GetStartingPosition(GameFullEvent game)
    {
        if (game.IsChess960)
        {
            return new ChessStartingPosition(game.InitialFen, true);
        }

        if (game.Variant.Equals("standard", StringComparison.OrdinalIgnoreCase) && game.InitialFen.Equals("startpos", StringComparison.OrdinalIgnoreCase))
        {
            return ChessStartingPosition.Standard;
        }

        throw new NotSupportedException($"Unsupported variant or starting position for game '{game.GameId}'.");
    }

    private static GameResult CreateResult(GameState state)
    {
        var result = state.Status is "aborted" or "noStart" ? "*" : state.Winner switch
        {
            ChessColor.White => "1-0",
            ChessColor.Black => "0-1",
            _ => "1/2-1/2"
        };

        return new GameResult(result, state.Status);
    }

    private static bool IsTransientLichessFailure(HttpRequestException exception)
    {
        if (exception.StatusCode is null)
        {
            return true;
        }

        var statusCode = (int)exception.StatusCode.Value;
        return exception.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || statusCode >= 500;
    }

    internal static string FormatTimeControl(int initialSeconds, int incrementSeconds)
    {
        var initial = initialSeconds % 60 == 0
            ? (initialSeconds / 60).ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{initialSeconds / 60}:{initialSeconds % 60:00}");

        return string.Create(CultureInfo.InvariantCulture, $"{initial}+{incrementSeconds}");
    }

    private static GameStatus CreateGameStatus(GameFullEvent game, GameState state, LichessAccount account, ChessColor botColor, ChessStartingPosition startingPosition)
    {
        var accountRating = FindAccountRating(game, account);
        var whiteRating = botColor == ChessColor.White ? game.WhiteRating ?? accountRating : game.WhiteRating;
        var blackRating = botColor == ChessColor.Black ? game.BlackRating ?? accountRating : game.BlackRating;

        var activeColor = state.IsFinished ? (ChessColor?)null : startingPosition.TurnAtPly(state.Moves.Count);

        return new GameStatus(game.GameId, game.Rated ? "rated" : "casual", game.Speed, FormatTimeControl(game.InitialSeconds, game.IncrementSeconds), game.WhiteName, game.WhiteTitle, whiteRating, game.BlackName, game.BlackTitle, blackRating, state.Moves.Count is 0 ? "-" : state.Moves[^1].Value, state.WhiteTimeMilliseconds, state.BlackTimeMilliseconds, activeColor) { MoveHistory = state.Moves, StartingPosition = startingPosition };
    }

    private static int? FindAccountRating(GameFullEvent game, LichessAccount account)
    {
        var performance = game.IsChess960 ? "chess960" : game.Speed;

        return account.Ratings.FirstOrDefault(rating => rating.Speed.Equals(performance, StringComparison.OrdinalIgnoreCase))?.Rating;
    }

    private sealed class GameSession
    {
        public ServerClockTracker ClockTracker { get; } = new();
        public GameFullEvent? Game { get; set; }
        public ChessStartingPosition StartingPosition { get; set; } = ChessStartingPosition.Standard;
        public string OpponentName { get; set; } = "unknown opponent";
        public GameResult? Result { get; set; }
        public int LastActedPly { get; set; } = -1;
        public int? RejectedMovePly { get; set; }
        public bool RefreshAfterRejectedMove { get; set; }
        public int LastPonderedPly { get; set; } = -1;
        public int LastSeenPly { get; set; }
        public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
        public bool StartMessageSent { get; set; }
        public DateTimeOffset? FirstMoveDeadline { get; set; }
        public bool OpponentFirstMoveTimedOut { get; set; }
        public int TransientFailureCount { get; set; }
    }
}
