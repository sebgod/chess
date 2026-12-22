using Chess.Lib;
using Chess.Lib.UI;
using Console.Lib;
using DIR.Lib;
using SharpAstro.Raster;
using Shouldly;
using Xunit;

namespace Chess.Tests;

/// <summary>
/// <see cref="PixelGameDisplay{TSurface}.TakeFrameDamage"/>: what a host that repaints only what changed
/// (Chess.GUI over SdlVulkan.Renderer's frame damage) is told to repaint. The rule under test is that a frame
/// narrows only when every change behind it was one GameUI bounded on the board and the chrome is as it was;
/// anything else is whole, because a rect too small leaves stale pixels and a rect too big costs only time.
/// </summary>
public sealed class PixelGameDisplayDamageTests
{
    private const int Width = 1600, Height = 1000;

    private static PixelGameDisplay<RgbaImage> NewDisplay(RgbaImageRenderer renderer, Game game)
    {
        var display = new PixelGameDisplay<RgbaImage>(renderer);
        display.ResetGame(game);
        display.TakeFrameDamage().ShouldBeNull("the first frame is whole: nothing is on screen yet");
        return display;
    }

    private static (int X, int Y) Centre(RectInt rect)
        => ((int)(rect.UpperLeft.X + rect.Width / 2), (int)(rect.UpperLeft.Y + rect.Height / 2));

    private static bool Covers(RectF32 region, RectInt rect)
        => region.X <= rect.UpperLeft.X && region.Y <= rect.UpperLeft.Y
           && region.X + region.Width >= rect.LowerRight.X && region.Y + region.Height >= rect.LowerRight.Y;

    [Fact]
    public void A_board_only_refresh_narrows_to_its_rects()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);
        var e2 = display.UI.SquareRect(Position.E2);

        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);

        var region = display.TakeFrameDamage();
        region.ShouldNotBeNull();
        Covers(region.Value, e2).ShouldBeTrue($"{region} must cover the square {e2}");
        region.Value.Width.ShouldBeLessThan(e2.Width + 8, "the square and a little slack, not the board");
    }

    [Fact]
    public void Refreshes_between_frames_accumulate_into_one_region()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);
        var e2 = display.UI.SquareRect(Position.E2);
        var e4 = display.UI.SquareRect(Position.E4);

        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);
        display.RenderMove(game, UIResponse.NeedsRefresh, [e4]);

        var region = display.TakeFrameDamage();
        region.ShouldNotBeNull();
        Covers(region.Value, e2).ShouldBeTrue();
        Covers(region.Value, e4).ShouldBeTrue();
    }

    [Theory]
    [InlineData(UIResponse.NeedsRefresh | UIResponse.IsUpdate)]
    [InlineData(UIResponse.NeedsRefresh | UIResponse.NeedsPiecePlacement)]
    [InlineData(UIResponse.NeedsRefresh | UIResponse.NeedsPromotionType)]
    public void A_response_that_changes_the_chrome_is_whole(UIResponse response)
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);

        display.RenderMove(game, response, [display.UI.SquareRect(Position.E2)]);

        display.TakeFrameDamage().ShouldBeNull("the rects cover the board, and this response changed more than the board");
    }

    [Fact]
    public void No_rects_is_whole()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);

        display.RenderMove(game, UIResponse.NeedsRefresh, []);

        display.TakeFrameDamage().ShouldBeNull("GameUI's empty rect list means repaint the frame");
    }

    [Fact]
    public void A_whole_request_wins_over_rects_in_either_order()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);
        var e2 = display.UI.SquareRect(Position.E2);

        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);
        display.PageHistory(-1);
        display.TakeFrameDamage().ShouldBeNull("rects, then a whole request");

        display.PageHistory(1);
        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);
        display.TakeFrameDamage().ShouldBeNull("a whole request, then rects");
    }

    [Fact]
    public void A_frame_the_display_was_not_asked_for_is_whole()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var display = NewDisplay(renderer, new Game());

        display.TakeFrameDamage().ShouldBeNull("an expose or a glyph arriving late: the display cannot say what it needs");
    }

    [Fact]
    public void A_status_line_that_changed_under_a_plain_refresh_is_whole_once()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);
        var e2 = display.UI.SquareRect(Position.E2);

        display.StatusOverride = "Link copied";
        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);
        display.TakeFrameDamage().ShouldBeNull("the status bar is outside the rects");

        display.RenderMove(game, UIResponse.NeedsRefresh, [e2]);
        display.TakeFrameDamage().ShouldNotBeNull("the chrome is as the last frame was decided on, so the rects hold again");
    }

    [Fact]
    public void The_drag_ghost_moving_across_the_board_repaints_its_footprints_alone()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var game = new Game();
        var display = NewDisplay(renderer, game);
        var ui = display.UI;
        ui.IsSetupMode = true;

        // Pick up d2 the way a press does (on the game thread, which tells the display with a whole repaint since the
        // status line now names the piece in hand), and show the ghost.
        var (dx, dy) = Centre(ui.SquareRect(Position.D2));
        ui.HandleMouseDown(dx, dy);
        display.RenderInitial(game);
        display.HandleDragPointer(new InputEvent.MouseMove(dx, dy)).ShouldBeTrue();
        display.TakeFrameDamage().ShouldBeNull("picking up changed the status line");

        var (tx, ty) = Centre(ui.SquareRect(Position.D4));
        display.HandleDragPointer(new InputEvent.MouseMove(tx, ty)).ShouldBeTrue();

        var region = display.TakeFrameDamage();
        region.ShouldNotBeNull("a ghost moving over the board repaints where it was and where it is, not the frame");
        Covers(region.Value, ui.SquareRect(Position.D2)).ShouldBeTrue("where the ghost was");
        Covers(region.Value, ui.SquareRect(Position.D4)).ShouldBeTrue("where the ghost is");
        (region.Value.Width * region.Value.Height).ShouldBeLessThan(Width * Height / 8f);
    }
}
