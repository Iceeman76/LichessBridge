namespace DotNetLab.LichessBridge.Domain;

public sealed record ChessStartingPosition
{
    public static ChessStartingPosition Standard { get; } = new("startpos", false);

    public ChessStartingPosition(string fen, bool isChess960)
    {
        if (isChess960)
        {
            var fields = fen.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            if (fields.Length != 6 || fields[1] is not ("w" or "b") || fen.Any(character => char.IsControl(character)) ||
                int.TryParse(fields[5], out var moveNumber) is false || moveNumber < 1)
            {
                throw new InvalidDataException("A Chess960 game requires a complete initial FEN.");
            }

            FirstTurn = fields[1] is "b" ? ChessColor.Black : ChessColor.White;
            FirstMoveNumber = moveNumber;

            if (FirstTurn is ChessColor.White && fields[2].Length is 4 && fields[3] is "-" && fields[4] is "0" && moveNumber is 1)
            {
                ScharnaglNumber = GetScharnaglNumber(fields[0]);
            }
        }

        Fen = fen;
        IsChess960 = isChess960;
    }

    public string Fen { get; }
    public bool IsChess960 { get; }
    public ChessColor FirstTurn { get; } = ChessColor.White;
    public int FirstMoveNumber { get; } = 1;
    public int? ScharnaglNumber { get; }

    public ChessColor TurnAtPly(int ply) => ply % 2 is 0 ? FirstTurn : FirstTurn is ChessColor.White ? ChessColor.Black : ChessColor.White;

    private static int? GetScharnaglNumber(string placement)
    {
        var ranks = placement.Split('/');

        if (ranks is not [var blackBackRank, "pppppppp", "8", "8", "8", "8", "PPPPPPPP", var whiteBackRank] ||
            whiteBackRank.Length is not 8 || blackBackRank.Equals(whiteBackRank.ToLowerInvariant(), StringComparison.Ordinal) is false)
        {
            return null;
        }

        var firstBishop = whiteBackRank.IndexOf('B');
        var secondBishop = whiteBackRank.LastIndexOf('B');
        var withoutBishops = whiteBackRank.Replace("B", string.Empty);

        if (withoutBishops.Length is not 6 || firstBishop % 2 == secondBishop % 2)
        {
            return null;
        }

        var queen = withoutBishops.IndexOf('Q');

        if (queen < 0)
        {
            return null;
        }

        var withoutQueen = withoutBishops.Remove(queen, 1);

        if (withoutQueen.Replace("N", string.Empty) is not "RKR")
        {
            return null;
        }

        var lightBishop = firstBishop % 2 is 1 ? firstBishop : secondBishop;
        var darkBishop = firstBishop % 2 is 0 ? firstBishop : secondBishop;
        var firstKnight = withoutQueen.IndexOf('N');
        var secondKnight = withoutQueen.LastIndexOf('N');
        var knightPair = firstKnight * (9 - firstKnight) / 2 + secondKnight - firstKnight - 1;

        return lightBishop / 2 + 4 * (darkBishop / 2 + 4 * (queen + 6 * knightPair));
    }
}
