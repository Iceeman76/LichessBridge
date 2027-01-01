using DotNetLab.LichessBridge.Domain;

namespace DotNetLab.LichessBridge.Tests;

public sealed class ChessTypesTests
{
    [TestCase("e2e4", "e2e4")]
    [TestCase("a7a8Q", "a7a8q")]
    public void AcceptsAndNormalizesUciMoves(string value, string expected)
    {
        Assert.That(new ChessMove(value).Value, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("e9e4")]
    [TestCase("e2e4x")]
    public void RejectsInvalidUciMoves(string? value)
    {
        Assert.That(ChessMove.TryParse(value, out _), Is.False);

        if (value is not null)
        {
            Assert.Throws<ArgumentException>(() => _ = new ChessMove(value));
        }
    }

    [TestCase("bbqnnrkr/pppppppp/8/8/8/8/PPPPPPPP/BBQNNRKR w HFhf - 0 1", 0)]
    [TestCase("rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1", 518)]
    [TestCase("rkrnnqbb/pppppppp/8/8/8/8/PPPPPPPP/RKRNNQBB w CAca - 0 1", 959)]
    [TestCase("5kr1/pppppppp/8/8/8/8/PPPPPPPP/5KR1 b Gg - 0 1", null)]
    [TestCase("bqbnrnkr/pppppppp/8/8/8/8/PPPPPPPP/BQBNRNKR w HEhe - 0 1", null)]
    public void IdentifiesTheScharnaglNumberOfAnInitialPosition(string fen, int? number)
    {
        Assert.That(new ChessStartingPosition(fen, true).ScharnaglNumber, Is.EqualTo(number));
    }

    [Test]
    public void SelectsClockForColor()
    {
        var clock = new ChessClock(100, 200);
        Assert.Multiple(() =>
        {
            Assert.That(clock.For(ChessColor.White), Is.EqualTo(100));
            Assert.That(clock.For(ChessColor.Black), Is.EqualTo(200));
        });
    }
}
