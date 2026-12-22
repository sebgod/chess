using System.Collections.Immutable;
using DIR.Lib;

namespace Chess.Lib.UI;

/// <summary>
/// The engine as an opponent, searching in-process on the calling thread.
///
/// <para>The counterpart to <c>Chess.UCI.UciPlayer</c>, which drives a separate engine process and can
/// answer "not yet". This one has no process to wait on: when asked on its turn it searches and
/// returns a move, so <see cref="TryMakeMove"/> blocks for as long as the search takes. That is what
/// Chess.Droid and Chess.Web already did before they shared a session — Droid from its SDL frame
/// callback, Web on its single WASM thread — and it is why <see cref="Difficulty"/> caps out at a
/// depth that stays answerable on those hosts.</para>
///
/// <para>A front-end that cannot afford to freeze while this runs should check
/// <see cref="GameSession.IsEngineTurn"/> and paint first; once the call has started it is too
/// late.</para>
/// </summary>
public sealed class LocalEnginePlayer(
    Side side, Difficulty difficulty = Difficulty.Normal, TimeProvider? timeProvider = null)
    : IGamePlayer, IAdjustableDifficulty
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>The side this engine plays.</summary>
    public Side Side { get; } = side;

    /// <summary>How deep it searches. Read per move, so a change applies to the very next one.</summary>
    public Difficulty Difficulty { get; set; } = difficulty;

    /// <summary>
    /// How many positions the last search looked at and how long that took; null before the first.
    /// Chess.Web judges from it whether the browser runs the engine at full speed.
    /// </summary>
    public EngineSearch? LastSearch { get; private set; }

    public PlayerMoveResult? TryMakeMove(GameUI ui)
    {
        var game = ui.Game;

        // The guard that makes an off-turn poll safe — GameSession asks every opponent on every tick
        // so a remote peer's departure is noticed promptly, and relies on this to not move out of turn.
        if (game.CurrentSide != Side || game.IsFinished || ui.IsSetupMode)
        {
            return null;
        }

        var start = _timeProvider.GetTimestamp();
        var result = new AiEngine(Side, Difficulty.ToSearchDepth()).Search(game);
        LastSearch = new EngineSearch(result.Nodes, _timeProvider.GetElapsedTime(start));

        if (result.BestMove is not { } action)
        {
            return null;
        }

        var (response, clips) = ui.TryPerformAction(action);
        return new PlayerMoveResult(response, clips);
    }
}

/// <summary>The size and duration of one search by <see cref="LocalEnginePlayer"/>.</summary>
/// <param name="Nodes">Positions searched. A forced move is played without a search and counts 1.</param>
/// <param name="Elapsed">Wall-clock time the search took.</param>
public readonly record struct EngineSearch(long Nodes, TimeSpan Elapsed);
