using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Chess.Lib;
using Chess.Net;
using Chess.Net.Cloud;
using SharpAstro.Firebase;
using Shouldly;
using Xunit;

namespace Chess.Tests.Cloud;

/// <summary>
/// The cloud courier's channel, tested with no cloud — the store is in memory and delivers
/// synchronously, so an exchange between two clients is deterministic (see
/// <see cref="InMemoryCloudStore"/>).
///
/// <para>What is under test is the one thing this class exists for: a database row holding a shared,
/// append-only move log, presented to <see cref="NetworkSession"/> as the stream of moves every
/// caller in <c>Chess.Net</c> already expects.</para>
/// </summary>
public class CloudGameConnectionTests
{
    private const string GameId = "g1";
    private const string Path = $"games/{GameId}";

    private static (InMemoryCloudStore Store, CloudGameConnection White, CloudGameConnection Black) TwoSeats()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"","n":0,"w":{"uid":"alice","name":"Alice"},"b":{"uid":"bob","name":"Bob"}}""");
        return (store,
            new CloudGameConnection(new InMemoryCloudDatabase(store, "alice"), GameId),
            new CloudGameConnection(new InMemoryCloudDatabase(store, "bob"), GameId));
    }

    private static List<string> Collect(CloudGameConnection conn)
    {
        List<string> lines = [];
        conn.LineReceived += lines.Add;
        conn.StartReceiving();
        return lines;
    }

    [Fact]
    public void Move_ReachesTheOtherSeat_AsAProtocolLine()
    {
        var (_, white, black) = TwoSeats();
        var heard = Collect(black);
        Collect(white);

        white.Send(SessionProtocol.EncodeMove("e2e4"));

        heard.ShouldHaveSingleItem();
        SessionProtocol.Parse(heard[0]).Kind.ShouldBe(SessionMessageKind.Move);
        SessionProtocol.Parse(heard[0]).Move.ShouldBe("e2e4");
    }

    /// <summary>
    /// The trap this class is built around. A subscription echoes our OWN append back, and a
    /// connection that surfaced it would hand the host its own move as the opponent's — which the
    /// rules engine would then reject, or worse, accept. Nothing arrives at the sender.
    /// </summary>
    [Fact]
    public void OwnMove_IsNotSurfacedBackToTheSender()
    {
        var (_, white, black) = TwoSeats();
        var mine = Collect(white);
        Collect(black);

        white.Send(SessionProtocol.EncodeMove("e2e4"));

        mine.ShouldBeEmpty();
    }

    [Fact]
    public void Moves_AlternateWithoutEitherSeatHearingItself()
    {
        var (store, white, black) = TwoSeats();
        var atWhite = Collect(white);
        var atBlack = Collect(black);

        white.Send(SessionProtocol.EncodeMove("e2e4"));
        black.Send(SessionProtocol.EncodeMove("e7e5"));
        white.Send(SessionProtocol.EncodeMove("g1f3"));

        atWhite.Count.ShouldBe(1);
        SessionProtocol.Parse(atWhite[0]).Move.ShouldBe("e7e5");
        atBlack.Count.ShouldBe(2);
        SessionProtocol.Parse(atBlack[0]).Move.ShouldBe("e2e4");
        SessionProtocol.Parse(atBlack[1]).Move.ShouldBe("g1f3");

        // The log is one string that only ever grows, which is exactly what the append-only rule
        // polices server-side — and what makes the row a link, decodable by GameLinkCodec.
        store.Read($"{Path}/g").ShouldBe("\"e2e4.e7e5.g1f3\"");
        store.Read($"{Path}/n").ShouldBe("3");
    }

    /// <summary>
    /// A row carries the whole game rather than the plies since you last looked, so opening a game in
    /// progress replays it. That is what makes correspondence play work at all: the app was closed for
    /// two days and nothing was buffered anywhere on its behalf.
    /// </summary>
    [Fact]
    public void OpeningAGameInProgress_ReplaysEveryPly()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"e2e4.e7e5.g1f3","n":3}""");

        var conn = new CloudGameConnection(new InMemoryCloudDatabase(store, "alice"), GameId);
        var heard = Collect(conn);

        heard.Count.ShouldBe(3);
        SessionProtocol.Parse(heard[0]).Move.ShouldBe("e2e4");
        SessionProtocol.Parse(heard[2]).Move.ShouldBe("g1f3");
    }

    /// <summary>…and a caller that already holds part of the game says so, and hears only the rest.</summary>
    [Fact]
    public void OpeningWithMovesAlreadyKnown_ReplaysOnlyTheRemainder()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"e2e4.e7e5.g1f3","n":3}""");

        var conn = new CloudGameConnection(new InMemoryCloudDatabase(store, "alice"), GameId, known: "e2e4.e7e5");
        var heard = Collect(conn);

        heard.ShouldHaveSingleItem();
        SessionProtocol.Parse(heard[0]).Move.ShouldBe("g1f3");
    }

    /// <summary>
    /// A refused append is a legitimate outcome — the opponent's ply landed first, or it was never our
    /// turn — and the server is the arbiter. What must not happen is the client going on believing the
    /// ply was taken: the next one would then extend a log the server never held, and the rules would
    /// refuse that too, silently and forever.
    /// </summary>
    [Fact]
    public async Task RefusedAppend_IsGivenBack_SoTheNextOneStillFits()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"","n":0}""");
        var db = new InMemoryCloudDatabase(store, "alice");
        var conn = new CloudGameConnection(db, GameId);
        Collect(conn);

        store.Refuse = (_, _) => true;
        conn.Send(SessionProtocol.EncodeMove("e2e4"));
        await Task.Yield();

        store.Refuse = null;
        conn.Send(SessionProtocol.EncodeMove("d2d4"));
        await Task.Yield();

        // Not "e2e4.d2d4": the refused ply was never ours to build on.
        store.Read($"{Path}/g").ShouldBe("\"d2d4\"");
        store.Read($"{Path}/n").ShouldBe("1");
    }

    /// <summary>
    /// "Not taken" is also what the database says of an append whose answer was lost on the way, and that one the row
    /// holds. Our own ply must not come back as the opponent's then, whenever the answer is given up: before the row has
    /// it, after that, or once the opponent has replied to it.
    /// </summary>
    [Theory]
    [InlineData(GivenUp.BeforeItLands)]
    [InlineData(GivenUp.OnceItHasLanded)]
    [InlineData(GivenUp.AfterTheReply)]
    public void AnAppendWhoseAnswerIsLost_IsStillOurOwn(GivenUp given)
    {
        var (store, _, blackConn) = TwoSeats();
        var db = new LosingAnswers(new InMemoryCloudDatabase(store, "alice"));
        using var white = new NetworkSession(new CloudGameConnection(db, GameId), Side.White, "Bob");
        using var black = new NetworkSession(blackConn, Side.Black, "Alice");

        foreach (var (move, reply) in (ReadOnlySpan<(string, string)>)[("e2e4", "e7e5"), ("g1f3", "b8c6"), ("f1b5", "a7a6")])
        {
            white.SendMove(move);
            if (given is GivenUp.BeforeItLands) db.GiveUp();
            db.Land();
            if (given is GivenUp.OnceItHasLanded) db.GiveUp();
            white.HasIncomingMove.ShouldBeFalse($"{move} is our own");
            black.TryDequeueMove(out var heard).ShouldBeTrue();
            heard.ShouldBe(move);

            black.SendMove(reply);
            if (given is GivenUp.AfterTheReply) db.GiveUp();
            white.TryDequeueMove(out var answer).ShouldBeTrue();
            answer.ShouldBe(reply);
            white.HasIncomingMove.ShouldBeFalse($"{reply} was the only one");
        }

        store.Read($"{Path}/g").ShouldBe("\"e2e4.e7e5.g1f3.b8c6.f1b5.a7a6\"");
        white.PeerLeft.ShouldBeFalse();
        black.PeerLeft.ShouldBeFalse();
    }

    /// <summary>When the client gives up waiting for an append's answer.</summary>
    public enum GivenUp
    {
        BeforeItLands,
        OnceItHasLanded,
        AfterTheReply,
    }

    /// <summary>A database that takes every append and answers none: when it lands and when the answer is given up is the test's.</summary>
    private sealed class LosingAnswers(ICloudDatabase inner) : ICloudDatabase
    {
        private Func<Task> _land = () => Task.CompletedTask;
        private TaskCompletionSource<bool> _answer = new TaskCompletionSource<bool>();

        public string Uid => inner.Uid;

        public Task<bool> UpdateAsync(string path, string json, CancellationToken ct = default)
        {
            _land = () => inner.UpdateAsync(path, json, ct);
            _answer = new TaskCompletionSource<bool>();
            return _answer.Task;
        }

        // The store delivers on the calling thread, so both are over when they return.
        public void Land() => _land().IsCompletedSuccessfully.ShouldBeTrue();
        public void GiveUp() => _answer.SetResult(false);

        public Task<bool> SignInAsync(CancellationToken ct = default) => inner.SignInAsync(ct);
        public Task<string?> GetAsync(string path, CancellationToken ct = default) => inner.GetAsync(path, ct);
        public Task<bool> SetAsync(string path, string json, CancellationToken ct = default) => inner.SetAsync(path, json, ct);
        public Task<bool> RemoveAsync(string path, CancellationToken ct = default) => inner.RemoveAsync(path, ct);
        public IDisposable Watch(string path, Action<string?> onValue) => inner.Watch(path, onValue);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>
    /// Append-only is a server rule, and a client that finds the stored history is not an extension of
    /// its own is looking at a game it can no longer reason about. Closing unwinds the host to the
    /// menu, which is the honest outcome; playing on would mean moving on a board that no longer
    /// matches the one of record.
    /// </summary>
    [Fact]
    public void HistoryThatIsNotAnExtensionOfOurs_ClosesTheConnection()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"e2e4","n":1}""");
        var conn = new CloudGameConnection(new InMemoryCloudDatabase(store, "alice"), GameId);
        Collect(conn);

        var closed = false;
        conn.Closed += () => closed = true;

        store.Set(Path, """{"g":"d2d4","n":1}""");

        closed.ShouldBeTrue();
        conn.IsConnected.ShouldBeFalse();
    }

    [Fact]
    public void GameThatVanishes_ClosesTheConnection()
    {
        var store = new InMemoryCloudStore();
        store.Set(Path, """{"g":"","n":0}""");
        var conn = new CloudGameConnection(new InMemoryCloudDatabase(store, "alice"), GameId);
        Collect(conn);

        var closed = false;
        conn.Closed += () => closed = true;

        store.Remove(Path);

        closed.ShouldBeTrue();
    }

    /// <summary>
    /// The point of the whole adapter: <see cref="NetworkSession"/> — and so <c>NetworkPlayer</c>, and
    /// so every host's drain loop — works over a database row without knowing there is one.
    /// </summary>
    [Fact]
    public void NetworkSession_RunsOverACloudRowUnchanged()
    {
        var (_, whiteConn, blackConn) = TwoSeats();
        using var white = new NetworkSession(whiteConn, Side.White, "Bob");
        using var black = new NetworkSession(blackConn, Side.Black, "Alice");

        white.SendMove("e2e4");
        black.TryDequeueMove(out var got).ShouldBeTrue();
        got.ShouldBe("e2e4");
        white.HasIncomingMove.ShouldBeFalse(); // its own move did not come back

        black.SendMove("e7e5");
        white.TryDequeueMove(out var reply).ShouldBeTrue();
        reply.ShouldBe("e7e5");
    }
}
