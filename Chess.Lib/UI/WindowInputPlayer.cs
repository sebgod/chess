using System.Collections.Concurrent;
using System.Collections.Immutable;
using DIR.Lib;

namespace Chess.Lib.UI;

/// <summary>
/// The local human at a window: an <see cref="IWidget"/> the host hands every key, press, release and wheel tick
/// (on its render thread), which <see cref="TryMakeMove"/> applies one per poll, in order, on the game thread.
/// Chess.GUI's player.
///
/// <para><b>Each event is applied to the board it was made on, or not at all.</b> The host says which game it is
/// showing (<c>shownGame</c>), and each event is stamped with that game and its ply count as it arrives. A poll drops an
/// event whose stamp no longer matches: the opponent moved after it was made (a click aimed at a board that has since
/// changed is a move nobody chose), the game was replaced (a new game, the end of setup, a reset), or no board was on
/// screen at all. An event made on the board as it now stands is applied however long it waited, which is the case
/// that matters most: the human's first click of a game, made while the engine was still starting and nothing was
/// polling yet. The player this replaces compared ply counts between polls instead, so its first poll of every game
/// saw a change from nothing and threw that click away.</para>
///
/// <para>A key whose meaning does not depend on the board (the keymap, back to the menu, a new game) is never stale:
/// the host injects F8 itself to unwind a game when a link arrives, and that has to land even when the opponent moved
/// in between.</para>
/// </summary>
public sealed class WindowInputPlayer(Func<Game?> shownGame) : IGamePlayer, IWidget
{
    private readonly record struct Stamped(InputEvent Event, Game? Game, int PlyCount);

    private readonly ConcurrentQueue<Stamped> _queue = new();
    private Game? _polledGame;
    private int _polledPlyCount = -1;

    /// <summary>Events waiting for a poll, stale ones included until a poll drops them.</summary>
    public int PendingCount => _queue.Count;

    public bool HandleInput(InputEvent evt)
    {
        if (evt is InputEvent.KeyDown(InputKey.F11, _)) return false;

        // Only what TryMakeMove consumes: a key, a press, a release or a wheel tick. MouseMove goes nowhere: it would
        // pile up (one per pixel of travel) behind the one-event-per-poll drain with no consumer, and the setup drag
        // needs only where a gesture ended, not the path it took. MouseUp is one event per gesture, so it costs nothing.
        if (evt is not (InputEvent.KeyDown or InputEvent.MouseDown or InputEvent.MouseUp or InputEvent.Scroll))
            return false;

        var game = shownGame();
        _queue.Enqueue(new Stamped(evt, game, game?.PlyCount ?? -1));
        if (UiTrace.Enabled) UiTrace.Write($"input queued {evt} on ply {game?.PlyCount.ToString() ?? "- (no board)"}");
        return true;
    }

    public PlayerMoveResult? TryMakeMove(GameUI ui)
    {
        var game = ui.Game;

        // A half-typed square (a file letter waiting for its rank) belongs to the position it was typed on.
        if (!ReferenceEquals(game, _polledGame) || game.PlyCount != _polledPlyCount)
        {
            ui.PendingFile = null;
            _polledGame = game;
            _polledPlyCount = game.PlyCount;
        }

        while (_queue.TryDequeue(out var stamped))
        {
            if (!IsBoardIndependent(stamped.Event)
                && (!ReferenceEquals(stamped.Game, game) || stamped.PlyCount != game.PlyCount))
            {
                if (UiTrace.Enabled)
                {
                    UiTrace.Write($"input DROPPED {stamped.Event}: made on "
                        + (stamped.Game is null ? "no board" : ReferenceEquals(stamped.Game, game) ? $"ply {stamped.PlyCount}" : "another game")
                        + $", the board is now at ply {game.PlyCount}");
                }
                continue;
            }

            var (response, clips) = stamped.Event switch
            {
                InputEvent.KeyDown k => ui.HandleKeyDown(k.Key, k.Modifiers),
                InputEvent.MouseDown m => ui.HandleMouseDown((int)m.X, (int)m.Y),
                InputEvent.MouseUp m => ui.HandlePointerUp((int)m.X, (int)m.Y),
                InputEvent.Scroll s => ui.HandleMouseWheel((int)s.Delta),
                _ => (UIResponse.None, ImmutableArray<RectInt>.Empty)
            };

            // What this event did to the board is the human's own doing, so it is not a change to forget input over.
            _polledPlyCount = game.PlyCount;

            if (UiTrace.Enabled)
            {
                UiTrace.Write($"input handled {stamped.Event} -> {response} {UiTrace.Describe(clips)}; selected {ui.Selected?.ToString() ?? "-"}, "
                    + $"in hand {ui.PickedUp?.ToString() ?? "-"}, placing {ui.PendingPlacement?.ToString() ?? "-"}, "
                    + $"ghost {UiTrace.Describe(ui.GhostRect)}");
            }

            return new PlayerMoveResult(response, clips);
        }

        return null;
    }

    /// <summary>The keymap (F1), back to the menu (F8) and a new game (F9) mean the same on any board.</summary>
    private static bool IsBoardIndependent(InputEvent evt)
        => evt is InputEvent.KeyDown(InputKey.F1 or InputKey.F8 or InputKey.F9, _);
}
