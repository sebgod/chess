using Chess.Lib;
using Chess.Lib.UI;
using Chess.Net;
using Shouldly;
using Xunit;

namespace Chess.Tests.Lan;

/// <summary>The opponent on the other end of a session, whose moves are its own word.</summary>
public class NetworkPlayerTests
{
    private static (NetworkPlayer Opponent, FakeLanConnection Theirs, GameUI Ui) WhiteOnTheOtherEnd()
    {
        var (ours, theirs) = FakeLanConnection.CreatePair();
        return (new NetworkPlayer(new NetworkSession(ours, Side.Black, "Ana")), theirs, new GameUI(new Game(), 800, 800));
    }

    [Fact]
    public async Task AMoveOfTheOtherEndIsPlayed()
    {
        var (opponent, theirs, ui) = WhiteOnTheOtherEnd();
        await using var _ = opponent;

        theirs.Send(SessionProtocol.EncodeMove("e2e4"));

        opponent.TryMakeMove(ui).ShouldNotBeNull().Response.HasFlag(UIResponse.NeedsRestart).ShouldBeFalse();
        ui.Game.PlyCount.ShouldBe(1);
    }

    /// <summary>Their side checks a move before it sends it, as ours does, so one that is none is from no game to go on with.</summary>
    [Theory]
    [InlineData("hello")]
    [InlineData("e2")]
    [InlineData("i9j0")]
    [InlineData("e7e8x")]
    [InlineData("e2e5")]    // a move, but none of a pawn
    [InlineData("e2e4q")]   // a promotion where there is none
    [InlineData("e7e5")]    // ours, not theirs
    public async Task AMoveThatIsNoneEndsTheGame(string sent)
    {
        var (opponent, theirs, ui) = WhiteOnTheOtherEnd();
        await using var _ = opponent;

        theirs.Send(SessionProtocol.EncodeMove(sent));

        opponent.TryMakeMove(ui).ShouldNotBeNull().Response.HasFlag(UIResponse.NeedsRestart).ShouldBeTrue();
    }

    [Fact]
    public async Task MoreMovesThanAGameHasEndIt()
    {
        var (ours, theirs) = FakeLanConnection.CreatePair();
        using var session = new NetworkSession(ours, Side.Black, "Ana");
        await using var _ = new NetworkPlayer(session);

        for (var i = 0; i < NetworkSession.MaxWaiting; i++)
        {
            theirs.Send(SessionProtocol.EncodeMove("e2e4"));
        }
        session.PeerLeft.ShouldBeFalse("a whole game may wait");

        theirs.Send(SessionProtocol.EncodeMove("e2e4"));
        session.PeerLeft.ShouldBeTrue();
    }
}
