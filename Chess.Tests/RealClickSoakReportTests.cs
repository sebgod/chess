using System.Diagnostics;
using System.Globalization;
using Chess.Lib;
using Shouldly;
using Xunit;

namespace Chess.Tests;

/// <summary>
/// The real-click soak's verdicts (<see cref="RealClickSoakTests"/>), from a made-up trace: what it calls a healthy click,
/// and how it names each way a click goes wrong. The soak itself needs a desktop; this does not.
/// </summary>
public sealed class RealClickSoakReportTests
{
    // The trace's clock starts at 0 here, so a Stopwatch reading is just milliseconds in its units.
    private static long At(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    private static RealClickSoakTests.Click Click(double down, double hold, int x = 100, int y = 200)
        => new(0, "select", Position.E2, x, y, x, y, At(down), At(down + hold));

    private static string Win(double at, string what, int x = 100, int y = 200, int age = 0, string note = "")
        => string.Create(CultureInfo.InvariantCulture,
            $"[ui {at,9:F1} T2 ] win WM_LBUTTON{what} at {x},{y} (screen {x},{y + 34}, client origin 0,34), taken {age} ms after its message time{note}");

    private static string Queued(double at, string what, int x = 100, int y = 200)
        => string.Create(CultureInfo.InvariantCulture,
            $"[ui {at,9:F1} T2 ] input queued Mouse{what} {{ X = {x}, Y = {y}, Button = Left, Modifiers = None }} on ply 0");

    private static RealClickSoakTests.SoakReport Analyze(string[] log, params RealClickSoakTests.Click[] clicks)
        => RealClickSoakTests.SoakReport.Analyze(log, clicks, traceClock: 0, launched: 0, seed: 1, notes: []);

    [Fact]
    public void A_click_that_arrives_on_time_and_apart_is_healthy()
    {
        var report = Analyze(
            [Win(1000.5, "DOWN"), Queued(1000.9, "Down"), Win(1090.4, "UP"), Queued(1090.8, "Up")],
            Click(1000, 90));

        report.Problems.ShouldBeEmpty();
        report.Text.ShouldContain("Every press and release arrived");
    }

    [Fact]
    public void A_press_and_release_that_arrive_together_are_called_bundled()
    {
        var report = Analyze(
            [Win(1100.2, "DOWN"), Queued(1100.4, "Down"), Win(1100.3, "UP"), Queued(1100.5, "Up")],
            Click(1000, 90));

        report.Problems.ShouldHaveSingleItem().ShouldContain("arrived together");
        // And the press is late from SendInput to SDL's pump, with Windows' own stamp just as late: it waited before
        // Windows gave it to this window, not in this window's queue.
        report.Problems[0].ShouldContain("Windows stamped it late");
    }

    [Fact]
    public void A_press_that_waited_in_the_window_queue_says_so()
    {
        var report = Analyze(
            [Win(1120.0, "DOWN", age: 118), Queued(1120.3, "Down"), Win(1120.1, "UP", age: 30), Queued(1120.4, "Up")],
            Click(1000, 90));

        report.Problems.ShouldHaveSingleItem().ShouldContain("it waited in this window's queue");
    }

    [Fact]
    public void A_press_SDL_took_but_the_game_never_got_is_called_lost()
    {
        var report = Analyze(
            [Win(1000.5, "DOWN"), Win(1090.4, "UP"), Queued(1090.8, "Up")],
            Click(1000, 90));

        report.Problems.ShouldHaveSingleItem().ShouldContain("SDL took the press from Windows at 1000.5 ms and the game never got it");
    }

    [Fact]
    public void A_press_SDL_would_ignore_as_a_duplicate_is_named()
    {
        var report = Analyze(
            [Win(1000.5, "DOWN", note: ", SDL WILL IGNORE IT (same lParam as the last mouse pointer update)"), Win(1090.4, "UP"), Queued(1090.8, "Up")],
            Click(1000, 90));

        report.Problems.ShouldHaveSingleItem().ShouldContain("SDL WILL IGNORE IT");
    }

    /// <summary>
    /// What the soak found on its second click: Windows had the press at a4, but SDL places a press where its last motion
    /// left the pointer, and no motion to a4 had reached it, so the game got the press on a2, where the pointer came from.
    /// </summary>
    [Fact]
    public void A_press_the_game_got_where_the_pointer_was_before_is_named_with_its_last_move()
    {
        const string lastMove = "; last WM_MOUSEMOVE at 822,1348, 610.0 ms before, NOT WHERE THIS ONE IS";
        var report = Analyze(
            [
                Win(2854.8, "DOWN", x: 820, y: 994, note: lastMove), Queued(2855.0, "Down", x: 822, y: 1348),
                Win(2995.1, "UP", x: 820, y: 994, note: "; no WM_MOUSEMOVE since the last button message"), Queued(2995.3, "Up", x: 822, y: 1348),
            ],
            Click(2853.9, 141, x: 820, y: 994));

        var problem = report.Problems.ShouldHaveSingleItem();
        problem.ShouldContain("the game got the press at 822,1348, not at 820,994 where Windows said it was");
        problem.ShouldContain("last WM_MOUSEMOVE at 822,1348");
        problem.ShouldContain("the game got the release at 822,1348");
    }

    [Fact]
    public void A_click_nothing_saw_is_called_missing()
    {
        var report = Analyze([], Click(1000, 90));

        report.Problems.ShouldHaveSingleItem().ShouldContain("the press never reached SDL's pump or the game");
    }

    [Fact]
    public void A_tap_is_not_called_bundled()
    {
        var report = Analyze(
            [Win(1000.5, "DOWN"), Queued(1000.7, "Down"), Win(1003.1, "UP"), Queued(1003.3, "Up")],
            Click(1000, 3));

        report.Problems.ShouldBeEmpty();
    }

    [Fact]
    public void Clicks_are_matched_in_order_by_where_they_were()
    {
        var report = Analyze(
            [
                Win(1000.5, "DOWN"), Queued(1000.7, "Down"), Win(1080.5, "UP"), Queued(1080.7, "Up"),
                Win(2000.5, "DOWN", x: 300), Queued(2000.7, "Down", x: 300), Win(2080.5, "UP", x: 300), Queued(2080.7, "Up", x: 300),
            ],
            Click(1000, 80), Click(2000, 80, x: 300));

        report.Problems.ShouldBeEmpty();
        report.Text.ShouldContain("n=   2");
    }
}
