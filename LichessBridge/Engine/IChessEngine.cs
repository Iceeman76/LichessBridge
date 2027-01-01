using DotNetLab.LichessBridge.Domain;

namespace DotNetLab.LichessBridge.Engine;

public interface IChessEngine : IAsyncDisposable
{
    bool IsRunning { get; }
    bool SupportsChess960 => false;
    event Action<EngineAnalysis>? AnalysisUpdated;
    event Action<EngineSearchStatus>? SearchStatusUpdated;
    event Action<string>? HintUpdated;
    Task StartAsync(CancellationToken cancellationToken);

    void ConfigureGame(ChessStartingPosition position)
    {
        if (position.IsChess960)
        {
            throw new NotSupportedException("The engine does not support Chess960 with the configured protocol.");
        }
    }

    Task SetRatingsAsync(int engineRating, int opponentRating, CancellationToken cancellationToken);
    Task SetPositionAsync(IReadOnlyList<ChessMove> moves, int initialSeconds, int incrementSeconds, CancellationToken cancellationToken);
    Task StartPonderingAsync(CancellationToken cancellationToken);
    Task StartPonderingAsync(ChessClock clock, CancellationToken cancellationToken) => StartPonderingAsync(cancellationToken);
    Task<ChessMove> GetMoveAsync(ChessColor engineColor, ChessClock clock, CancellationToken cancellationToken);
    Task SendResultAsync(GameResult result, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public interface IChessEngineFactory
{
    IChessEngine Create();
}
