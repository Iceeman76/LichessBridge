using System.Diagnostics;
using System.Globalization;
using DotNetLab.LichessBridge.Diagnostics;
using DotNetLab.LichessBridge.Configuration;
using DotNetLab.LichessBridge.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetLab.LichessBridge.Engine;

public sealed class WinBoardEngineFactory(IOptions<EngineOptions> options, ILoggerFactory loggerFactory) : IChessEngineFactory
{
    public IChessEngine Create()
    {
        var logger = loggerFactory.CreateLogger<WinBoardEngine>();
        var transport = new ProcessEngineTransport(options.Value, logger);

        return new WinBoardEngine(options.Value, logger, transport);
    }
}

public sealed class WinBoardEngine : IChessEngine
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinimumMoveTimeout = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan EmergencyMoveGrace = TimeSpan.FromMilliseconds(750);
    private const int NetworkSafetyMilliseconds = 1000;
    public bool IsRunning => transport.IsRunning;
    private readonly EngineOptions options;
    private readonly ILogger<WinBoardEngine> logger;
    private readonly IEngineTransport transport;
    private readonly SanMoveConverter moveConverter = new();
    private WinBoardCastling? chess960Castling;
    private ChessStartingPosition startingPosition = ChessStartingPosition.Standard;
    private bool supportsSetBoard;
    private bool supportsFischerRandom;

    public bool SupportsChess960 => supportsSetBoard && supportsFischerRandom;

    private bool isStarted;
    private bool isStopped;
    private bool usesUserMoveCommand;
    private bool isPositionInitialized;
    private bool isPondering;
    private bool isAnalyzing;
    private IReadOnlyList<ChessMove> currentPosition = [];
    private IReadOnlyList<ChessMove> pendingMoves = [];
    private readonly CancellationTokenSource pollingStop = new();
    private Task? pollingTask;
    private int searchActive;

    public event Action<EngineAnalysis>? AnalysisUpdated;
    public event Action<EngineSearchStatus>? SearchStatusUpdated;
    public event Action<string>? HintUpdated;

    internal WinBoardEngine(EngineOptions options, ILogger<WinBoardEngine> logger, IEngineTransport transport)
    {
        this.options = options;
        this.logger = logger;
        this.transport = transport;
        transport.OutputReceived += HandleOutput;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (isStarted)
        {
            throw new InvalidOperationException("The engine has already been started.");
        }

        if (File.Exists(options.Path) is false && transport is ProcessEngineTransport)
        {
            throw new FileNotFoundException("Chess engine executable was not found.", options.Path);
        }

        await transport.StartAsync(cancellationToken);
        isStarted = true;
        await SendAsync("xboard", cancellationToken);
        await SendAsync("protover 2", cancellationToken);
        await CompleteHandshakeAsync(cancellationToken);
        await SendAsync("post", cancellationToken);

        foreach (var command in options.StartupCommands)
        {
            await SendAsync(command, cancellationToken);
        }

        if (options.SearchStatusPollMilliseconds > 0)
        {
            pollingTask = PollSearchStatusAsync(TimeSpan.FromMilliseconds(options.SearchStatusPollMilliseconds), pollingStop.Token);
        }
    }

    public void ConfigureGame(ChessStartingPosition position)
    {
        EnsureRunning();

        if (position.IsChess960 && SupportsChess960 is false)
        {
            throw new NotSupportedException("The WinBoard engine must advertise fischerandom and setboard for Chess960.");
        }

        if (isPositionInitialized && startingPosition.Equals(position) is false)
        {
            throw new InvalidDataException("The starting position changed after the game was initialized.");
        }

        startingPosition = position;
        chess960Castling = position.IsChess960 ? new WinBoardCastling(position) : null;
    }

    public async Task SetPositionAsync(IReadOnlyList<ChessMove> moves, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken)
    {
        EnsureRunning();

        if (MoveTiming.Current is { } positionTiming)
        {
            positionTiming.LeftAnalysis = isAnalyzing;
        }

        if (isAnalyzing)
        {
            await SendAsync("exit", cancellationToken);
            isAnalyzing = false;
        }

        Interlocked.Exchange(ref searchActive, 0);
        var canContinuePosition = isPositionInitialized && StartsWith(moves, currentPosition) && (options.Ponder is false || moves.Count - currentPosition.Count <= 1);

        if (canContinuePosition)
        {
            pendingMoves = [.. moves.Skip(currentPosition.Count)];

            return;
        }

        await SendAsync("new", cancellationToken);

        if (startingPosition.IsChess960)
        {
            await SendAsync("variant fischerandom", cancellationToken);
        }

        if (options.Ponder)
        {
            await SendAsync("hard", cancellationToken);
        }

        await SendAsync("force", cancellationToken);

        if (startingPosition.IsChess960)
        {
            await SendAsync($"setboard {startingPosition.Fen}", cancellationToken);
        }

        await SendAsync($"level 0 {FormatBaseTime(initialSeconds)} {incrementSeconds}", cancellationToken);

        for (var index = 0; index < moves.Count; index++)
        {
            await SendAsync(FormatMoveCommand(moves[index], moves.Take(index)), cancellationToken);
        }

        currentPosition = [.. moves];
        pendingMoves = [];
        isPositionInitialized = true;
        isPondering = false;
    }

    public Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken)
    {
        EnsureRunning();

        return SendAsync($"ratings {engineRating} {opponentRating}", cancellationToken);
    }

    public async Task StartPonderingAsync(CancellationToken cancellationToken)
    {
        EnsureRunning();

        if (options.Ponder is false || isPositionInitialized is false || isAnalyzing)
        {
            return;
        }

        if (isPondering)
        {
            await ActivateSearchStatusAsync(cancellationToken);

            return;
        }

        await SendAsync("analyze", cancellationToken);
        isAnalyzing = true;
        await ActivateSearchStatusAsync(cancellationToken);
    }

    public async Task<ChessMove> GetMoveAsync(ChessColor engineColor, ChessClock clock, CancellationToken cancellationToken)
    {
        EnsureRunning();
        var timing = MoveTiming.Current;

        if (timing is not null)
        {
            timing.PonderEnabled = options.Ponder;
            timing.WasPondering = isPondering;
        }

        var opponentColor = engineColor == ChessColor.White ? ChessColor.Black : ChessColor.White;
        var engineTime = Math.Max(0, clock.For(engineColor) - options.MoveOverheadMilliseconds);
        await SendAsync($"time {MillisecondsToCentiseconds(engineTime)}", cancellationToken);
        await SendAsync($"otim {MillisecondsToCentiseconds(clock.For(opponentColor))}", cancellationToken);

        for (var index = 0; index < pendingMoves.Count; index++)
        {
            await SendAsync(FormatMoveCommand(pendingMoves[index], currentPosition.Concat(pendingMoves.Take(index))), cancellationToken);
        }

        currentPosition = [.. currentPosition, .. pendingMoves];
        var continuesPondering = options.Ponder && isPondering && pendingMoves.Count == 1;
        pendingMoves = [];

        if (timing is not null)
        {
            timing.SearchPath = continuesPondering ? "continue-pondering" : "new-search";
        }

        if (continuesPondering is false)
        {
            await SendAsync("go", cancellationToken);
        }

        await ActivateSearchStatusAsync(cancellationToken);
        var moveTimeout = CalculateMoveTimeout(clock, engineColor, options.MoveOverheadMilliseconds);
        logger.LogDebug("Waiting up to {Timeout} for engine move with {Remaining} ms remaining on the Lichess clock", moveTimeout, clock.For(engineColor));

        if (timing is not null)
        {
            timing.WaitStarted = Stopwatch.GetTimestamp();
        }

        ChessMove move;
        try
        {
            move = await ReceiveMoveAsync(moveTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Engine did not move before the safety deadline; sending WinBoard '?' to request an immediate move");
            await SendAsync("?", cancellationToken);
            move = await ReceiveMoveAsync(EmergencyMoveGrace, cancellationToken);
        }

        currentPosition = [.. currentPosition, move];
        isPondering = options.Ponder;

        if (options.Ponder)
        {
            await SendAsync("hint", cancellationToken);
            await ActivateSearchStatusAsync(cancellationToken);
        }

        if (options.Ponder is false)
        {
            Interlocked.Exchange(ref searchActive, 0);
            await SendAsync("force", cancellationToken);
            isPondering = false;
        }

        return move;
    }

    public Task SendResultAsync(GameResult result, CancellationToken cancellationToken)
    {
        var reason = result.Reason.Replace('{', '(').Replace('}', ')');

        return SendAsync($"result {result.Result} {{{reason}}}", cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (isStarted is false || isStopped)
        {
            return;
        }

        isStopped = true;
        Interlocked.Exchange(ref searchActive, 0);
        pollingStop.Cancel();

        if (pollingTask is not null)
        {
            try
            {
                await pollingTask;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Search status polling failed before the engine stopped");
            }
        }

        try
        {
            if (transport.IsRunning)
            {
                await SendAsync("quit", cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Could not send the engine quit command");
        }
        finally
        {
            await transport.StopAsync(cancellationToken);
        }

        logger.LogInformation("Chess engine stopped");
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
                pollingStop.Dispose();
            }
        }
    }

    private static int MillisecondsToCentiseconds(int milliseconds) => Math.Max(0, milliseconds / 10);

    private static TimeSpan CalculateMoveTimeout(ChessClock clock, ChessColor engineColor, int moveOverheadMilliseconds = 0)
    {
        var remainingMilliseconds = Math.Max(0, clock.For(engineColor));
        var reserveMilliseconds = Math.Max(0, moveOverheadMilliseconds) + NetworkSafetyMilliseconds + (int)EmergencyMoveGrace.TotalMilliseconds;
        var timeoutMilliseconds = Math.Max(MinimumMoveTimeout.TotalMilliseconds, remainingMilliseconds - reserveMilliseconds);

        return TimeSpan.FromMilliseconds(timeoutMilliseconds);
    }

    private async Task CompleteHandshakeAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(StartupTimeout);
        try
        {
            while (true)
            {
                var response = await transport.ReceiveAsync(timeout.Token);
                var line = response.Line;

                if (line.StartsWith("feature ", StringComparison.OrdinalIgnoreCase) && line.Contains("myname=", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("Engine features: {Features}", line[8..]);
                }

                if (line.StartsWith("feature ", StringComparison.OrdinalIgnoreCase))
                {
                    supportsSetBoard |= HasFeature(line, "setboard", "1");
                    var variants = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(token => token.StartsWith("variants=", StringComparison.OrdinalIgnoreCase));
                    supportsFischerRandom |= variants?["variants=".Length..].Trim('"').Split(',').Contains("fischerandom", StringComparer.OrdinalIgnoreCase) is true;
                }

                if (HasFeature(line, "usermove", "1"))
                {
                    usesUserMoveCommand = true;
                }

                if (HasFeature(line, "usermove", "0"))
                {
                    usesUserMoveCommand = false;
                }

                if (HasFeature(line, "san", "1"))
                {
                    await SendAsync("rejected san", cancellationToken);
                }

                if (line.StartsWith("feature ", StringComparison.OrdinalIgnoreCase) && line.Contains("done=1", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            throw new TimeoutException("The engine did not complete its WB/2 feature handshake.");
        }
    }

    private async Task<ChessMove> ReceiveMoveAsync(TimeSpan moveTimeout, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(moveTimeout);
        try
        {
            while (true)
            {
                var response = await transport.ReceiveAsync(timeout.Token);
                var line = response.Line;

                if (line.StartsWith("move ", StringComparison.OrdinalIgnoreCase) is false)
                {
                    continue;
                }

                if (MoveTiming.Current is { } timing)
                {
                    timing.EngineReceived = Stopwatch.GetTimestamp();
                    timing.GetMoveUtc = DateTimeOffset.UtcNow;
                    timing.StdoutRead = response.ReadTimestamp;
                    timing.StdoutUtc = response.ReadUtc;
                }

                var moveValue = line[5..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

                return ParseMove(moveValue);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            throw new TimeoutException($"Engine did not return a move within {moveTimeout.TotalMilliseconds:0} ms.");
        }
    }

    private ChessMove ParseMove(string moveValue)
    {
        var timing = MoveTiming.Current;
        var started = Stopwatch.GetTimestamp();
        var isUci = ChessMove.TryParse(moveValue, out var move);

        if (timing is not null)
        {
            timing.EngineMoveFormat = isUci ? "uci" : "san";
        }

        try
        {
            return isUci ? move : chess960Castling?.Parse(moveValue, currentPosition) ?? moveConverter.ConvertToUci(moveValue, currentPosition);
        }
        finally
        {
            if (timing is not null)
            {
                timing.MoveConversionMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
        }
    }

    private async Task SendAsync(string command, CancellationToken cancellationToken)
    {
        EnsureRunning();
        await transport.SendAsync(command, cancellationToken);
    }

    private void EnsureRunning()
    {
        if (isStarted is false)
        {
            throw new InvalidOperationException("The engine has not been started.");
        }

        if (transport.IsRunning is false)
        {
            throw new InvalidOperationException($"The engine exited with code {transport.ExitCode}.");
        }
    }

    private static string FormatBaseTime(int seconds) => string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}:{seconds % 60:00}");

    private static bool StartsWith(IReadOnlyList<ChessMove> position, IReadOnlyList<ChessMove> prefix) => prefix.Count <= position.Count && prefix.Select((move, index) => move == position[index]).All(matches => matches);

    private string FormatMoveCommand(ChessMove move, IEnumerable<ChessMove> history)
    {
        var notation = chess960Castling?.Format(move, history) ?? move.Value;

        return usesUserMoveCommand ? $"usermove {notation}" : notation;
    }

    private static bool HasFeature(string line, string name, string value) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains($"{name}={value}", StringComparer.OrdinalIgnoreCase);

    private void HandleOutput(string line)
    {
        if (EngineSearchStatus.TryParse(line, out var searchStatus) && searchStatus is not null)
        {
            SearchStatusUpdated?.Invoke(searchStatus);

            return;
        }

        if (line.StartsWith("Hint:", StringComparison.OrdinalIgnoreCase))
        {
            var hint = line[5..].Trim();

            if (string.IsNullOrWhiteSpace(hint) is false)
            {
                HintUpdated?.Invoke(hint);
            }

            return;
        }

        if (EngineAnalysis.TryParse(line, out var analysis) && analysis is not null)
        {
            AnalysisUpdated?.Invoke(analysis);
        }
    }

    private async Task PollSearchStatusAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (Volatile.Read(ref searchActive) is 1 && transport.IsRunning)
                {
                    await SendAsync(".", cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ActivateSearchStatusAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref searchActive, 1);

        if (options.SearchStatusPollMilliseconds > 0)
        {
            await SendAsync(".", cancellationToken);
        }
    }
}
