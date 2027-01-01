using DotNetLab.LichessBridge.Domain;

namespace DotNetLab.LichessBridge.Engine;

internal sealed class WinBoardCastling(ChessStartingPosition position)
{
    private readonly IReadOnlyList<Castle> castles = ReadCastles(position.Fen);

    public string Format(ChessMove move, IEnumerable<ChessMove> history)
    {
        var castle = castles.FirstOrDefault(castle => castle.Move == move && CastleRightRemains(castle, history));

        return castle?.Notation ?? move.Value;
    }

    public ChessMove Parse(string notation, IReadOnlyList<ChessMove> history)
    {
        var color = position.TurnAtPly(history.Count);
        var normalized = notation.Replace('0', 'O').TrimEnd('+', '#');
        var castle = castles.FirstOrDefault(castle => castle.Color == color && castle.Notation == normalized && CastleRightRemains(castle, history));

        return castle?.Move ?? throw new InvalidDataException($"Invalid Chess960 WinBoard move '{notation}'.");
    }

    private static bool CastleRightRemains(Castle castle, IEnumerable<ChessMove> history) =>
        history.Any(move => move.Value.StartsWith(castle.King, StringComparison.Ordinal) ||
            move.Value.StartsWith(castle.Rook, StringComparison.Ordinal) || move.Value.AsSpan(2, 2).SequenceEqual(castle.Rook.AsSpan())) is false;

    private static IReadOnlyList<Castle> ReadCastles(string fen)
    {
        var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var ranks = fields[0].Split('/');
        var castles = new List<Castle>();

        foreach (var right in fields[2].Where(right => right is not '-'))
        {
            var white = char.IsUpper(right);
            var rank = string.Concat((white ? ranks[^1] : ranks[0]).Select(piece => char.IsAsciiDigit(piece) ? new string('.', piece - '0') : piece.ToString()));
            var kingFile = rank.IndexOf(white ? 'K' : 'k');
            var rook = white ? 'R' : 'r';
            var rookFile = char.ToUpperInvariant(right) switch
            {
                'K' => rank.LastIndexOf(rook),
                'Q' => rank.IndexOf(rook),
                var file => file - 'A'
            };

            if (kingFile is < 0 or > 7 || rookFile is < 0 or > 7 || rookFile >= rank.Length || rank[rookFile] != rook || kingFile == rookFile)
            {
                throw new InvalidDataException("Invalid Chess960 castling rights in the initial FEN.");
            }

            var homeRank = white ? '1' : '8';
            var kingSquare = $"{(char)('a' + kingFile)}{homeRank}";
            var rookSquare = $"{(char)('a' + rookFile)}{homeRank}";
            var notation = rookFile > kingFile ? "O-O" : "O-O-O";
            castles.Add(new Castle(white ? ChessColor.White : ChessColor.Black, kingSquare, rookSquare, notation));
        }

        return castles;
    }

    private sealed record Castle(ChessColor Color, string King, string Rook, string Notation)
    {
        public ChessMove Move => new(King + Rook);
    }
}
