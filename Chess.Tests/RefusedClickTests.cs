using Chess.Lib;
using Chess.Lib.UI;
using Console.Lib;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using SharpAstro.Raster;
using Shouldly;
using Xunit;

namespace Chess.Tests;

/// <summary>
/// A click on an own piece that has no legal move is refused visibly (<see cref="GameUI.Refused"/>): the piece shakes and
/// its square is outlined, fading, for <see cref="GameUI.RefusalDuration"/>. It used to do nothing at all, which looks
/// exactly like a click that never arrived.
/// </summary>
public sealed class RefusedClickTests
{
    private static (int X, int Y) CentreOf(GameUI ui, Position position)
    {
        var rect = ui.SquareRect(position);
        return ((int)((rect.UpperLeft.X + rect.LowerRight.X) / 2), (int)((rect.UpperLeft.Y + rect.LowerRight.Y) / 2));
    }

    private static (UIResponse Response, System.Collections.Immutable.ImmutableArray<RectInt> Clips) Click(GameUI ui, Position position)
    {
        var (x, y) = CentreOf(ui, position);
        return ui.HandleMouseDown(x, y);
    }

    [Fact]
    public void A_click_on_an_own_piece_that_cannot_move_is_refused_where_it_can_be_seen()
    {
        var ui = new GameUI(new Game(), 800, 600);

        var (response, clips) = Click(ui, Position.A1);

        ui.Refused.ShouldBe(Position.A1);
        ui.Selected.ShouldBeNull();
        response.ShouldBe(UIResponse.NeedsRefresh);
        clips.ShouldHaveSingleItem().ShouldBe(ui.RefusalRect!.Value);
        // The square and as far as the piece swings past it.
        ui.RefusalRect!.Value.Width.ShouldBeGreaterThan(ui.SquareRect(Position.A1).Width);
    }

    [Fact]
    public void The_selected_piece_stays_selected_when_another_that_cannot_move_is_refused()
    {
        var ui = new GameUI(new Game(), 800, 600);
        Click(ui, Position.E2);

        Click(ui, Position.A1);

        ui.Selected.ShouldBe(Position.E2);
        ui.Refused.ShouldBe(Position.A1);
    }

    [Fact]
    public void A_piece_that_can_move_is_selected_not_refused()
    {
        var ui = new GameUI(new Game(), 800, 600);

        Click(ui, Position.E2);

        ui.Selected.ShouldBe(Position.E2);
        ui.Refused.ShouldBeNull();
    }

    [Fact]
    public void An_opponent_piece_is_not_refused()
    {
        var ui = new GameUI(new Game(), 800, 600);

        Click(ui, Position.A8).Response.ShouldBe(UIResponse.None);

        ui.Refused.ShouldBeNull();
    }

    [Fact]
    public void Typing_the_square_of_a_piece_that_cannot_move_is_refused_too()
    {
        var ui = new GameUI(new Game(), 800, 600);

        ui.HandleKeyDown(InputKey.A, InputModifier.None);
        ui.HandleKeyDown(InputKey.D1, InputModifier.None);

        ui.Refused.ShouldBe(Position.A1);
    }

    [Fact]
    public void The_shake_plays_out_and_is_then_forgotten()
    {
        var clock = new FakeTimeProvider();
        var ui = new GameUI(new Game(), 800, 600) { TimeProvider = clock };
        Click(ui, Position.A1);

        ui.RefusalProgress.ShouldBe(0);
        clock.Advance(GameUI.RefusalDuration / 2);
        ui.RefusalProgress!.Value.ShouldBe(0.5, 0.01);
        ui.EndRefusalIfDone().ShouldBeFalse("it is still playing");

        clock.Advance(GameUI.RefusalDuration / 2);
        ui.RefusalProgress.ShouldBeNull();
        ui.EndRefusalIfDone().ShouldBeTrue();
        ui.Refused.ShouldBeNull();
        ui.RefusalRect.ShouldBeNull();
    }

    /// <summary>
    /// A frame at the first swing's peak: the square outlined in orange. Writes refused-click-shake.png beside the test
    /// binary to look at.
    /// </summary>
    [Fact]
    public void A_frame_mid_shake_outlines_the_square_in_orange()
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        var clock = new FakeTimeProvider();
        var display = new PixelGameDisplay<RgbaImage>(renderer);
        display.ResetGame(new Game());
        display.UI.TimeProvider = clock;
        var (x, y) = CentreOf(display.UI, Position.A1);
        display.UI.HandleMouseDown(x, y);
        clock.Advance(GameUI.RefusalDuration / 12);

        display.Render();

        var surface = renderer.Surface;
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "refused-click-shake.png"),
            SharpAstro.Png.PngWriter.Encode(surface.Pixels, surface.Width, surface.Height));
        var square = display.UI.SquareRect(Position.A1);
        var orange = 0;
        for (var py = (int)square.UpperLeft.Y; py < square.LowerRight.Y; py++)
        {
            for (var px = (int)square.UpperLeft.X; px < square.LowerRight.X; px++)
            {
                var i = (py * surface.Width + px) * 4;
                if (surface.Pixels[i] > 0xE0 && surface.Pixels[i + 1] < 0x70 && surface.Pixels[i + 2] < 0x30) orange++;
            }
        }
        orange.ShouldBeGreaterThan((int)square.Width * 4, "an orange outline runs round the refused square");
    }

    /// <summary>The display keeps asking for frames while the shake plays, and stops once a frame has drawn it at rest.</summary>
    [Fact]
    public void The_display_asks_for_frame_after_frame_until_the_shake_is_over()
    {
        using var renderer = new RgbaImageRenderer(1600, 1000);
        var clock = new FakeTimeProvider();
        var game = new Game();
        var display = new PixelGameDisplay<RgbaImage>(renderer);
        display.ResetGame(game);
        display.UI.TimeProvider = clock;
        display.Render();
        _ = display.HasPendingUpdate;
        _ = display.TakeFrameDamage();

        var (x, y) = CentreOf(display.UI, Position.A1);
        var (response, clips) = display.UI.HandleMouseDown(x, y);
        display.RenderMove(game, response, clips);
        display.HasPendingUpdate.ShouldBeTrue("the click owes a frame");

        // Mid-shake: drawing a frame asks for the next, over the refusal alone.
        clock.Advance(GameUI.RefusalDuration / 3);
        _ = display.TakeFrameDamage();
        display.Render();
        display.HasPendingUpdate.ShouldBeTrue("a frame mid-shake asks for the next");
        var region = display.TakeFrameDamage();
        region.ShouldNotBeNull("the shake's frames repaint its square, not the whole window");

        // Over: one frame draws it at rest and asks for nothing more.
        clock.Advance(GameUI.RefusalDuration);
        display.Render();
        display.HasPendingUpdate.ShouldBeFalse("the shake is over");
        display.UI.Refused.ShouldBeNull();
    }
}
