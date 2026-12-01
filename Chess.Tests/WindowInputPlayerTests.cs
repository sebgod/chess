using Chess.Lib;
using Chess.Lib.UI;
using Chess.UCI;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace Chess.Tests;

/// <summary>
/// <see cref="WindowInputPlayer"/>, Chess.GUI's human: input arrives on the render thread, is stamped with the board on
/// screen, and the game thread applies it one per poll, to that board or not at all.
/// </summary>
public sealed class WindowInputPlayerTests
{
    private static (int X, int Y) CentreOf(GameUI ui, Position position)
    {
        var rect = ui.SquareRect(position);
        return ((int)((rect.UpperLeft.X + rect.LowerRight.X) / 2), (int)((rect.UpperLeft.Y + rect.LowerRight.Y) / 2));
    }

    private static InputEvent.MouseDown Press(GameUI ui, Position position)
    {
        var (x, y) = CentreOf(ui, position);
        return new InputEvent.MouseDown(x, y);
    }

    private static void Play(Game game, string move)
        => game.TryMove(UciMove.Parse(move)).IsMoveOrCapture().ShouldBeTrue(move);

    /// <summary>
    /// The bug: the board shows while the engine is still starting, and nothing polls the player until it has. The
    /// player it replaces saw its first poll as a change of ply (from nothing) and threw the waiting click away.
    /// </summary>
    [Fact]
    public void A_click_made_before_the_first_poll_of_a_game_is_applied()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);

        player.HandleInput(Press(ui, Position.E2)).ShouldBeTrue();

        player.TryMakeMove(ui).ShouldNotBeNull();
        ui.Selected.ShouldBe(Position.E2);
    }

    [Fact]
    public void A_click_made_while_the_opponent_was_to_move_is_dropped_once_it_has_moved()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);
        Play(game, "e2e4");

        // Made on the board after e4, aimed at a position the engine is about to change.
        player.HandleInput(Press(ui, Position.D2));
        Play(game, "e7e5");

        player.TryMakeMove(ui).ShouldBeNull();
        ui.Selected.ShouldBeNull();
        player.PendingCount.ShouldBe(0);
    }

    [Fact]
    public void A_click_made_after_the_opponent_moved_is_applied_however_long_it_waits()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);
        Play(game, "e2e4");
        Play(game, "e7e5");

        player.HandleInput(Press(ui, Position.D2));

        player.TryMakeMove(ui).ShouldNotBeNull();
        ui.Selected.ShouldBe(Position.D2);
    }

    [Fact]
    public void Input_left_over_from_the_previous_game_is_dropped()
    {
        var previous = new Game();
        var shown = previous;
        var player = new WindowInputPlayer(() => shown);
        var previousUi = new GameUI(previous, 800, 600);
        player.HandleInput(Press(previousUi, Position.E2));

        var next = new Game();
        shown = next;
        var ui = new GameUI(next, 800, 600);

        player.TryMakeMove(ui).ShouldBeNull();
        ui.Selected.ShouldBeNull();
    }

    [Fact]
    public void Input_with_no_board_on_screen_is_dropped()
    {
        Game? shown = null;
        var player = new WindowInputPlayer(() => shown);
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        player.HandleInput(Press(ui, Position.E2));

        shown = game;

        player.TryMakeMove(ui).ShouldBeNull();
        ui.Selected.ShouldBeNull();
    }

    /// <summary>The host injects F8 to unwind a game when a link arrives; that must land even if the opponent moved first.</summary>
    [Fact]
    public void Back_to_the_menu_survives_an_opponent_move()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);
        Play(game, "e2e4");

        player.HandleInput(new InputEvent.KeyDown(InputKey.F8));
        Play(game, "e7e5");

        var result = player.TryMakeMove(ui);
        result.ShouldNotBeNull();
        result.Value.Response.HasFlag(UIResponse.NeedsRestart).ShouldBeTrue();
    }

    [Fact]
    public void Events_are_applied_one_per_poll_in_the_order_they_came()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);

        player.HandleInput(Press(ui, Position.E2));
        player.HandleInput(Press(ui, Position.E4));

        player.TryMakeMove(ui).ShouldNotBeNull();
        ui.Selected.ShouldBe(Position.E2);
        game.PlyCount.ShouldBe(0);

        player.TryMakeMove(ui).ShouldNotBeNull();
        game.PlyCount.ShouldBe(1);
        game.Board[Position.E4].ShouldBe(new Piece(PieceType.Pawn, Side.White));
    }

    [Fact]
    public void A_half_typed_square_is_forgotten_when_the_opponent_moves()
    {
        var game = new Game();
        var ui = new GameUI(game, 800, 600);
        var player = new WindowInputPlayer(() => game);
        Play(game, "e2e4");
        Play(game, "e7e5");

        player.HandleInput(new InputEvent.KeyDown(InputKey.D));
        player.TryMakeMove(ui).ShouldNotBeNull();
        ui.PendingFile.ShouldBe(Lib.File.D);

        Play(game, "d2d4");
        Play(game, "d7d5");

        player.TryMakeMove(ui).ShouldBeNull();
        ui.PendingFile.ShouldBeNull();
    }

    [Fact]
    public void Pointer_motion_and_the_fullscreen_key_are_not_queued()
    {
        var game = new Game();
        var player = new WindowInputPlayer(() => game);

        player.HandleInput(new InputEvent.MouseMove(10, 10)).ShouldBeFalse();
        player.HandleInput(new InputEvent.KeyDown(InputKey.F11)).ShouldBeFalse();

        player.PendingCount.ShouldBe(0);
    }
}
