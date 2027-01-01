using DotNetLab.LichessBridge.Domain;
using DotNetLab.LichessBridge.Engine;

namespace DotNetLab.LichessBridge.Status;

public sealed class GameStatusFormatter
{
    private SanMoveConverter converter = new();
    private GameStatus? previous;
    private GameStatus? formatted;

    public GameStatus Format(GameStatus game)
    {
        if (ReferenceEquals(game, previous))
        {
            return formatted!;
        }

        if (game.MoveHistory is not { } moves)
        {
            return game;
        }

        if (previous?.GameId is { } previousGameId && previousGameId.Equals(game.GameId, StringComparison.Ordinal) is false)
        {
            converter = new SanMoveConverter();
        }

        var startingPosition = game.StartingPosition;
        var lastMove = "-";

        if (moves.Count > 0)
        {
            var ply = moves.Count - 1;
            var move = startingPosition.IsChess960 ? moves[ply].Value : converter.ConvertLastMoveToSan(moves);
            var moveNumber = startingPosition.FirstMoveNumber + (ply + (startingPosition.FirstTurn is ChessColor.Black ? 1 : 0)) / 2;
            var separator = startingPosition.TurnAtPly(ply) is ChessColor.Black ? " ..." : " ";
            lastMove = $"{moveNumber}.{separator}{move}";
        }

        formatted = game with { LastMove = lastMove };
        previous = game;

        return formatted;
    }
}
