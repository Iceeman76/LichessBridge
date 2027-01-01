using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Diagnostics;
using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Status;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Engine;

public sealed class UciEngineFactory(IOptions<EngineOptions> options, ILoggerFactory loggerFactory, ConsoleOutputPolicy? outputPolicy = null, IOptions<EngineLoggingOptions>? loggingOptions = null) : IChessEngineFactory
{
    public IChessEngine Create()
    {
        var logger = loggerFactory.CreateLogger<UciEngine>();
        var infoLogger = loggerFactory.CreateLogger($"{typeof(UciEngine).FullName}.InfoString");

        return new UciEngine(options.Value, logger, new ProcessEngineTransport(options.Value, logger, EngineProtocol.Uci), outputPolicy, loggingOptions?.Value ?? new EngineLoggingOptions(), infoLogger);
    }
}

public sealed class UciEngine : IChessEngine
{
    private static readonly TimeSpan EmergencyMoveGrace = TimeSpan.FromMilliseconds(750);
    private readonly EngineOptions options;
    private readonly ILogger<UciEngine> logger;
    private readonly IEngineTransport transport;
    private readonly ConsoleOutputPolicy? outputPolicy;
    private readonly EngineLoggingOptions loggingOptions;
    private readonly ILogger infoLogger;
    private readonly Channel<string> infoMessages = Channel.CreateBounded<string>(new BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private Task? infoLoggingTask;
    private long droppedInfoMessages;
    private readonly Dictionary<string, UciOption> advertisedOptions = new(StringComparer.OrdinalIgnoreCase);
    private ChessStartingPosition startingPosition = ChessStartingPosition.Standard;
    private IReadOnlyList<ChessMove> currentPosition = [];
    private IReadOnlyList<ChessMove> searchPosition = [];
    private UciSearchInfo searchInfo = new();
    private readonly SanMoveConverter legalMoveCounter = new();
    private readonly Lock moveCounterLock = new();
    private Task<int?>? legalMoveCount;
    private int searchGeneration;
    private int analysisSign = 1;
    private ChessMove? predictedMove;
    private ChessColor? engineColor;
    private ChessClock lastClock;
    private (int Engine, int Opponent) gameRatings;
    private int incrementMilliseconds;
    private SearchMode searchMode;
    private bool isStarted;
    private bool isStopped;
    private bool isGameInitialized;
    private bool isUnusable;

    internal UciEngine(EngineOptions options, ILogger<UciEngine> logger, IEngineTransport transport, ConsoleOutputPolicy? outputPolicy, EngineLoggingOptions loggingOptions, ILogger infoLogger)
    {
        this.options = options;
        this.logger = logger;
        this.transport = transport;
        this.outputPolicy = outputPolicy;
        this.loggingOptions = loggingOptions;
        this.infoLogger = infoLogger;
        transport.OutputReceived += HandleOutput;
    }

    public bool IsRunning => transport.IsRunning && isUnusable is false;
    public bool SupportsChess960 => advertisedOptions.TryGetValue("UCI_Chess960", out var option) && option.Type is "check";
    public event Action<EngineAnalysis>? AnalysisUpdated;
    public event Action<EngineSearchStatus>? SearchStatusUpdated;
    public event Action<string>? HintUpdated;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (isStarted)
        {
            throw new InvalidOperationException("The engine has already been started.");
        }

        if (options.StartupCommands.Length > 0)
        {
            throw new InvalidOperationException("Configure UCI engines through Engine:Uci:Options instead of StartupCommands.");
        }

        infoLoggingTask = Task.Run(LogInfoMessagesAsync);
        await transport.StartAsync(cancellationToken);
        isStarted = true;
        await SendAsync("uci", cancellationToken);
        await ReadHandshakeAsync(cancellationToken);

        foreach (var (name, value) in options.Uci.Options)
        {
            if (name.Equals("Ponder", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Configure pondering through Engine:Ponder instead of Engine:Uci:Options:Ponder.");
            }

            if (advertisedOptions.TryGetValue(name, out var option) is false)
            {
                throw new InvalidOperationException($"The UCI engine does not support option '{name}'.");
            }

            await SendAsync(option.FormatCommand(value), cancellationToken);
        }

        if (advertisedOptions.TryGetValue("Ponder", out var ponderOption))
        {
            await SendAsync(ponderOption.FormatCommand(options.Ponder ? "true" : "false"), cancellationToken);
        }

        await WaitUntilReadyAsync(cancellationToken);
        logger.LogInformation("UCI engine initialized with {OptionCount} advertised options; pondering={Ponder}", advertisedOptions.Count, options.Ponder);
    }

    public void ConfigureGame(ChessStartingPosition position)
    {
        EnsureRunning();

        if (position.IsChess960 && SupportsChess960 is false)
        {
            throw new NotSupportedException("The UCI engine does not advertise UCI_Chess960.");
        }

        if (isGameInitialized && position != startingPosition)
        {
            throw new InvalidDataException("The starting position changed after the game was initialized.");
        }

        startingPosition = position;
    }

    public async Task SetPositionAsync(IReadOnlyList<ChessMove> moves, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken)
    {
        EnsureRunning();
        var continuesPondering = searchMode is SearchMode.Ponder && searchPosition.SequenceEqual(moves);

        if (MoveTiming.Current is { } timing)
        {
            timing.PonderEnabled = options.Ponder;
            timing.WasPondering = searchMode is SearchMode.Ponder;
            timing.LeftAnalysis = searchMode is SearchMode.Analysis;
        }

        if (continuesPondering is false)
        {
            await StopSearchAsync(cancellationToken);
        }

        if (isGameInitialized is false)
        {
            if (SupportsChess960)
            {
                await SendAsync(advertisedOptions["UCI_Chess960"].FormatCommand(startingPosition.IsChess960 ? "true" : "false"), cancellationToken);
            }

            await SendAsync("ucinewgame", cancellationToken);

            if (advertisedOptions.TryGetValue("Alarm Game Ratings", out var ratingsOption))
            {
                var ratings = FormattableString.Invariant($"{gameRatings.Engine} {gameRatings.Opponent}");
                await SendAsync(ratingsOption.FormatCommand(ratings), cancellationToken);
            }

            await WaitUntilReadyAsync(cancellationToken);
            lastClock = new ChessClock(initialSeconds * 1000, initialSeconds * 1000);
            isGameInitialized = true;
        }

        if (currentPosition.SequenceEqual(moves) is false && continuesPondering is false)
        {
            predictedMove = null;
        }

        currentPosition = [.. moves];
        incrementMilliseconds = incrementSeconds * 1000;

    }

    public Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken)
    {
        gameRatings = (engineRating, opponentRating);

        return Task.CompletedTask;
    }

    public Task StartPonderingAsync(CancellationToken cancellationToken) => StartPonderingAsync(lastClock, cancellationToken);

    public async Task StartPonderingAsync(ChessClock clock, CancellationToken cancellationToken)
    {
        EnsureRunning();

        if (options.Ponder is false || isGameInitialized is false || searchMode is not SearchMode.Idle)
        {
            return;
        }

        lastClock = clock;
        engineColor ??= startingPosition.TurnAtPly(currentPosition.Count + 1);

        if (predictedMove is { } prediction)
        {
            searchPosition = [.. currentPosition, prediction];
            StartSearchStatus(searchPosition);
            await SendPositionAsync(searchPosition, cancellationToken);
            searchMode = SearchMode.Ponder;
            await SendAsync(FormatGo(clock, true), cancellationToken);
            HintUpdated?.Invoke(prediction.Value);
        }
        else
        {
            searchPosition = currentPosition;
            StartSearchStatus(searchPosition);
            await SendPositionAsync(searchPosition, cancellationToken);
            searchMode = SearchMode.Analysis;
            await SendAsync("go infinite", cancellationToken);
        }
    }

    public async Task<ChessMove> GetMoveAsync(ChessColor color, ChessClock clock, CancellationToken cancellationToken)
    {
        EnsureRunning();

        if (isGameInitialized is false)
        {
            throw new InvalidOperationException("Set the position before requesting a UCI engine move.");
        }

        engineColor = color;
        lastClock = clock;
        var timing = MoveTiming.Current;
        var moveStarted = timing?.ReceivedTimestamp ?? Stopwatch.GetTimestamp();
        var continuesPondering = searchMode is SearchMode.Ponder && searchPosition.SequenceEqual(currentPosition);

        if (timing is not null)
        {
            timing.PonderEnabled = options.Ponder;
            timing.WasPondering |= searchMode is SearchMode.Ponder;
            timing.SearchPath = continuesPondering ? "continue-pondering" : "new-search";
        }

        try
        {
            if (continuesPondering)
            {
                await SendAsync("ponderhit", cancellationToken);
                searchMode = SearchMode.Move;
            }
            else
            {
                await StopSearchAsync(cancellationToken);
                searchPosition = currentPosition;
                StartSearchStatus(searchPosition);
                await SendPositionAsync(searchPosition, cancellationToken);
                searchMode = SearchMode.Move;
                await SendAsync(FormatGo(clock, false), cancellationToken);
            }

            if (timing is not null)
            {
                timing.WaitStarted = Stopwatch.GetTimestamp();
            }

            EngineOutput response;
            var remaining = Math.Max(0, clock.For(color) - options.MoveOverheadMilliseconds);
            var submissionReserve = Math.Min(remaining / 2.0, Math.Clamp(remaining * 0.375, 220, 1000));
            var stopReserve = Math.Min(remaining / 6.0, EmergencyMoveGrace.TotalMilliseconds);
            var replyDeadline = remaining - submissionReserve;
            try
            {
                var searchWait = TimeSpan.FromMilliseconds(Math.Max(1, replyDeadline - stopReserve - Stopwatch.GetElapsedTime(moveStarted).TotalMilliseconds));
                response = await ReadResponseAsync("bestmove", searchWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("UCI engine did not move before the safety deadline; requesting an immediate move with stop");
                await SendAsync("stop", cancellationToken);
                var stopWait = TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(EmergencyMoveGrace.TotalMilliseconds, replyDeadline - Stopwatch.GetElapsedTime(moveStarted).TotalMilliseconds)));
                response = await ReadResponseAsync("bestmove", stopWait, cancellationToken);
            }

            searchMode = SearchMode.Idle;
            RecordResponseTiming(response, timing);
            var move = ParseBestMove(response.Line, timing);
            currentPosition = [.. currentPosition, move];

            return move;
        }
        catch (Exception exception)
        {
            if (exception is TimeoutException)
            {
                isUnusable = true;
            }

            await CleanUpFailedSearchAsync();

            throw;
        }
    }

    public async Task SendResultAsync(GameResult result, CancellationToken cancellationToken)
    {
        await StopSearchAsync(cancellationToken);

        if (isGameInitialized && advertisedOptions.TryGetValue("Alarm Game Result", out var resultOption) && result.Result is "1-0" or "0-1" or "1/2-1/2")
        {
            await SendAsync(resultOption.FormatCommand(result.Result), cancellationToken);
            await WaitUntilReadyAsync(cancellationToken);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (isStarted is false || isStopped)
        {
            return;
        }

        isStopped = true;
        Interlocked.Increment(ref searchGeneration);
        await CleanUpFailedSearchAsync();

        if (transport.IsRunning)
        {
            await transport.SendAsync("quit", cancellationToken);
        }

        await transport.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync(CancellationToken.None);
        }
        finally
        {
            try
            {
                await transport.DisposeAsync();
            }
            finally
            {
                transport.OutputReceived -= HandleOutput;
                infoMessages.Writer.TryComplete();

                if (infoLoggingTask is not null)
                {
                    await infoLoggingTask;
                }
            }
        }
    }

    private async Task ReadHandshakeAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ResponseTimeout);
        try
        {
            while (true)
            {
                var response = await transport.ReceiveAsync(timeout.Token);
                var line = response.Line.Trim();

                if (line is "uciok")
                {
                    return;
                }

                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

                if (fields.FirstOrDefault() is "option")
                {
                    var option = UciOption.Parse(line);
                    advertisedOptions[option.Name] = option;
                }
                else if (fields.Length > 2 && fields[0] is "id" && fields[1] is "name")
                {
                    logger.LogInformation("UCI engine identified as {Name}", string.Join(' ', fields[2..]));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            throw new TimeoutException("The engine did not complete its UCI handshake.");
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        await SendAsync("isready", cancellationToken);
        await ReadResponseAsync("readyok", ResponseTimeout, cancellationToken);
    }

    private async Task<EngineOutput> ReadResponseAsync(string expected, TimeSpan wait, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait);
        try
        {
            while (true)
            {
                var response = await transport.ReceiveAsync(timeout.Token);
                var command = response.Line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

                if (command == expected)
                {
                    return response;
                }

                if (command is "bestmove")
                {
                    throw new InvalidDataException($"Received an unexpected UCI bestmove while waiting for {expected}.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            throw new TimeoutException($"UCI engine did not return {expected} within {wait.TotalMilliseconds:0} ms.");
        }
    }

    private async Task StopSearchAsync(CancellationToken cancellationToken)
    {
        if (searchMode is SearchMode.Idle)
        {
            return;
        }

        await transport.SendAsync("stop", cancellationToken);
        try
        {
            await ReadResponseAsync("bestmove", ResponseTimeout, cancellationToken);
        }
        catch
        {
            isUnusable = true;

            throw;
        }
        searchMode = SearchMode.Idle;
        predictedMove = null;
    }

    private async Task CleanUpFailedSearchAsync()
    {
        if (isUnusable || searchMode is SearchMode.Idle || transport.IsRunning is false)
        {
            return;
        }

        try
        {
            await StopSearchAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            isUnusable = true;
            logger.LogWarning(exception, "Could not synchronize the stopped UCI search; the engine must be restarted");
        }
    }

    private ChessMove ParseBestMove(string line, MoveTiming? timing)
    {
        var started = Stopwatch.GetTimestamp();
        var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (fields.Length < 2 || ChessMove.TryParse(fields[1], out var move) is false)
        {
            throw new InvalidDataException($"UCI engine returned no playable move: '{line}'.");
        }

        predictedMove = fields.Length >= 4 && fields[2] is "ponder" && ChessMove.TryParse(fields[3], out var prediction) ? prediction : null;

        if (timing is not null)
        {
            timing.EngineMoveFormat = "uci";
            timing.MoveConversionMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        return move;
    }

    private static void RecordResponseTiming(EngineOutput response, MoveTiming? timing)
    {
        if (timing is not null)
        {
            timing.EngineReceived = Stopwatch.GetTimestamp();
            timing.GetMoveUtc = DateTimeOffset.UtcNow;
            timing.StdoutRead = response.ReadTimestamp;
            timing.StdoutUtc = response.ReadUtc;
        }
    }

    private Task SendPositionAsync(IReadOnlyList<ChessMove> moves, CancellationToken cancellationToken)
    {
        var root = startingPosition.IsChess960 ? $"position fen {startingPosition.Fen}" : "position startpos";

        return SendAsync(moves.Count is 0 ? root : $"{root} moves {string.Join(' ', moves.Select(move => move.Value))}", cancellationToken);
    }

    private string FormatGo(ChessClock clock, bool ponder)
    {
        var white = Math.Max(0, clock.WhiteMilliseconds - (engineColor is ChessColor.White ? options.MoveOverheadMilliseconds : 0));
        var black = Math.Max(0, clock.BlackMilliseconds - (engineColor is ChessColor.Black ? options.MoveOverheadMilliseconds : 0));

        return string.Create(CultureInfo.InvariantCulture, $"go{(ponder ? " ponder" : string.Empty)} wtime {white} btime {black} winc {incrementMilliseconds} binc {incrementMilliseconds}");
    }

    private Task SendAsync(string command, CancellationToken cancellationToken)
    {
        EnsureRunning();

        return transport.SendAsync(command, cancellationToken);
    }

    private void HandleOutput(string line)
    {
        var payload = line.AsSpan().TrimStart();

        if (payload.StartsWith("info", StringComparison.Ordinal) is false || payload.Length > 4 && char.IsWhiteSpace(payload[4]) is false)
        {
            return;
        }

        payload = payload[4..].TrimStart();

        if (payload.StartsWith("string", StringComparison.Ordinal) && (payload.Length is 6 || char.IsWhiteSpace(payload[6])))
        {
            var message = payload[6..].TrimStart();
            var level = loggingOptions.EngineInfoStringLogLevel;

            if (message.IsEmpty is false && level is not LogLevel.None && infoLogger.IsEnabled(level))
            {
                if (infoMessages.Writer.TryWrite(message.ToString()) is false)
                {
                    Interlocked.Increment(ref droppedInfoMessages);
                }
            }

            return;
        }

        var updated = Volatile.Read(ref searchInfo).Update(line, out var analysisInfo);

        if (updated is null)
        {
            return;
        }

        Volatile.Write(ref searchInfo, updated);

        if (analysisInfo is not null)
        {
            AnalysisUpdated?.Invoke(analysisInfo.ToAnalysis(Volatile.Read(ref analysisSign)));
        }

        var count = Volatile.Read(ref legalMoveCount);
        var total = count is { IsCompletedSuccessfully: true } ? count.Result ?? 0 : 0;
        SearchStatusUpdated?.Invoke(updated.ToSearchStatus(total));
    }

    private async Task LogInfoMessagesAsync()
    {
        await foreach (var message in infoMessages.Reader.ReadAllAsync())
        {
            infoLogger.Log(loggingOptions.EngineInfoStringLogLevel, EngineLogEvents.UciInfoString, "{Engine}: {Message}", options.Name, message);
            var dropped = Interlocked.Exchange(ref droppedInfoMessages, 0);

            if (dropped > 0)
            {
                logger.LogWarning("Dropped {Count} UCI info string messages because the logging queue was full", dropped);
            }
        }
    }

    private void StartSearchStatus(IReadOnlyList<ChessMove> position)
    {
        var generation = Interlocked.Increment(ref searchGeneration);
        var rootColor = startingPosition.TurnAtPly(position.Count);
        Volatile.Write(ref analysisSign, rootColor == engineColor ? 1 : -1);
        Volatile.Write(ref searchInfo, new UciSearchInfo());

        if (startingPosition.IsChess960 || outputPolicy?.IsQuiet is true)
        {
            Volatile.Write(ref legalMoveCount, null);

            return;
        }

        var calculation = Task.Run<int?>(() =>
        {
            try
            {
                int total;
                lock (moveCounterLock)
                {
                    if (outputPolicy?.IsQuiet is true || generation < Volatile.Read(ref searchGeneration))
                    {
                        return null;
                    }

                    total = legalMoveCounter.CountLegalMoves(position);
                }

                return total;
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Could not determine the UCI root move count for display");

                return null;
            }
        });
        Volatile.Write(ref legalMoveCount, calculation);
        _ = PublishMoveCountAsync(calculation, generation);
    }

    private async Task PublishMoveCountAsync(Task<int?> calculation, int generation)
    {
        await Task.Yield();
        var total = await calculation;

        if (total is { } count && generation == Volatile.Read(ref searchGeneration))
        {
            SearchStatusUpdated?.Invoke(Volatile.Read(ref searchInfo).ToSearchStatus(count));
        }
    }

    private void EnsureRunning()
    {
        if (isStarted is false || isStopped || IsRunning is false)
        {
            throw new InvalidOperationException("The UCI engine is not running or requires a restart.");
        }
    }

    private TimeSpan ResponseTimeout => TimeSpan.FromSeconds(options.Uci.ResponseTimeoutSeconds);

    private enum SearchMode
    {
        Idle,
        Move,
        Ponder,
        Analysis
    }
}
