using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chess.Lib;
using Chess.Net;
using Shouldly;
using Xunit;

namespace Chess.Tests.Lan;

/// <summary>
/// The session channel's wire format. The discovery half (ANNOUNCE/BYE, name encoding, foreign-datagram
/// tolerance) moved out with the beacon and is covered by LAN.Lib's own LanProtocolTests.
/// </summary>
public class SessionProtocolTests
{
    [Theory]
    [InlineData(Side.White)]
    [InlineData(Side.Black)]
    public void Invite_RoundTrips_Color(Side color)
    {
        var msg = SessionProtocol.Parse(SessionProtocol.EncodeInvite("peer-1", "Bob", color));

        msg.Kind.ShouldBe(SessionMessageKind.Invite);
        msg.PeerId.ShouldBe("peer-1");
        msg.Name.ShouldBe("Bob");
        msg.Color.ShouldBe(color);
    }

    [Theory]
    [InlineData("Alice Smith")]        // spaces would split tokens without url-encoding
    [InlineData("møøse 🐴")]           // unicode
    [InlineData("a b\tc")]             // whitespace variety
    public void Invite_NameWithSpecialChars_SurvivesEncoding(string name)
    {
        var msg = SessionProtocol.Parse(SessionProtocol.EncodeInvite("id", name, Side.White));

        msg.Kind.ShouldBe(SessionMessageKind.Invite);
        msg.Name.ShouldBe(name);
    }

    [Fact]
    public void Invite_EmptyName_RoundTripsAsEmpty()
    {
        // The "-" sentinel: an empty token would be dropped by RemoveEmptyEntries and shift the colour.
        var msg = SessionProtocol.Parse(SessionProtocol.EncodeInvite("id", "", Side.Black));

        msg.Kind.ShouldBe(SessionMessageKind.Invite);
        msg.Name.ShouldBe("");
        msg.Color.ShouldBe(Side.Black);
    }

    [Theory]
    [InlineData("e2e4")]
    [InlineData("e7e8q")] // promotion token must survive
    [InlineData("a1h8")]
    public void Move_RoundTrips(string uci)
    {
        var msg = SessionProtocol.Parse(SessionProtocol.EncodeMove(uci));

        msg.Kind.ShouldBe(SessionMessageKind.Move);
        msg.Move.ShouldBe(uci);
    }

    [Fact]
    public void Accept_Decline_Resign_Parse()
    {
        SessionProtocol.Parse(SessionProtocol.EncodeAccept()).Kind.ShouldBe(SessionMessageKind.Accept);
        SessionProtocol.Parse(SessionProtocol.EncodeDecline()).Kind.ShouldBe(SessionMessageKind.Decline);
        SessionProtocol.Parse(SessionProtocol.EncodeResign()).Kind.ShouldBe(SessionMessageKind.Resign);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("hello world")]                 // wrong magic
    [InlineData("CHESSLAN 1")]                  // no verb
    [InlineData("CHESSLAN 1 INVITE id")]        // invite missing name+colour
    [InlineData("SALAN 1 ANNOUNCE id chess 1 Seb")] // a discovery beacon is NOT a session line
    [InlineData("SOMETHINGELSE 1 MOVE e2e4")]   // foreign magic
    public void Parse_ForeignOrGarbled_ReturnsUnknown(string line)
    {
        SessionProtocol.Parse(line).Kind.ShouldBe(SessionMessageKind.Unknown);
    }

    [Theory]
    [InlineData("")]
    [InlineData("one\ntwo\r\n", "one", "two")]
    [InlineData("one\n\nthe last has no end", "one", "", "the last has no end")]
    public async Task Lines_AreHandedOnOneByOne(string sent, params string[] expected)
    {
        var lines = new List<string>();

        await SessionProtocol.ReadLinesAsync(new StringReader(sent), lines.Add, TestContext.Current.CancellationToken);

        lines.ShouldBe(expected);
    }

    /// <summary>The invite of a player whose whole name is the longest emoji there are still fits.</summary>
    [Fact]
    public async Task ALineIsReadUpToTheLongestThatIsOurs()
    {
        var invite = SessionProtocol.EncodeInvite("peer-1", string.Concat(Enumerable.Repeat("👩🏽‍👩🏽‍👧🏽‍👦🏽", PlayerName.MaxLength)), Side.White);
        var longest = new string('x', SessionProtocol.MaxLineLength);
        var lines = new List<string>();

        await SessionProtocol.ReadLinesAsync(new StringReader($"{invite}\n{longest}\n{longest}\r\n{longest}x\nnever read"), lines.Add, TestContext.Current.CancellationToken);

        lines.ShouldBe([invite, longest, longest]);
    }

    /// <summary>Whoever sends a line without an end is not listened to for longer than a line may be.</summary>
    [Fact]
    public async Task ALineWithoutEndEndsTheReading()
    {
        var endless = new Endless();

        await SessionProtocol.ReadLinesAsync(endless, _ => Assert.Fail("there was no line"), TestContext.Current.CancellationToken);

        endless.Read.ShouldBeLessThan(2 * SessionProtocol.MaxLineLength);
    }

    /// <summary>Ends only far past the bound, so that a lost bound fails the test and does not fill the memory.</summary>
    private sealed class Endless : TextReader
    {
        public new int Read { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Read >= 4 * SessionProtocol.MaxLineLength) return new(0);
            buffer.Span.Fill('x');
            Read += buffer.Length;
            return new(buffer.Length);
        }
    }
}
