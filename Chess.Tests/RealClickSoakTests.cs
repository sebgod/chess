using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Chess.Lib;
using Chess.UCI;
using SdlVulkan.Renderer.Inspector.Client;
using Shouldly;
using Xunit;
using Directory = System.IO.Directory;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Chess.Tests;

/// <summary>
/// Clicks the real Chess.GUI window with real mouse input, as a person does, a few hundred times, and checks that every
/// press and every release reached the game, on time and apart. The inspector's clicks cannot find what this is for: they
/// are pushed into SDL's queue and skip Windows and SDL's Windows code, and that is where a click a person makes goes
/// first. These are <c>SendInput</c>, so they take the whole road: Windows, SDL's pump, the renderer's loop, the host,
/// the game's input queue.
///
/// <para>Every click is timed at each stage from the GUI's own trace (CHESS_UI_LOG): the "win" line when SDL takes the
/// message from Windows (with its age from the message's own time), the "input queued" line when the game's player gets
/// it. The test's readings go on the same timeline through the trace's clock, which the inspector reports. A click that
/// goes wrong is named with the stage it went wrong at: Windows gave it late, SDL took it late, SDL or the app lost or
/// held it, or its press and release arrived together.</para>
///
/// <para>It plays White against the engine by clicks, as a person does: the piece, then its square, a legal move picked
/// at random; the engine's reply; again, with F9 for a new game when one ends. Holds run from a tap to a slow press,
/// some with the pointer drifting two pixels while held; thinking time between moves runs from a fraction of a second
/// to several, long enough now and then for the loop to settle into its idle wait. Now and then the piece is clicked a
/// second time, and now and then an empty square is clicked while the engine thinks.</para>
///
/// <para><b>It moves the real mouse pointer</b> for some minutes, so it runs only when asked: in a GUI lane
/// (DIR_INSPECTOR=1 and a DIR_INSPECTOR_TOKEN) with CHESS_REAL_INPUT=1, on Windows. It stops without clicking if
/// anything but the chess window is under the pointer, or if the pointer was moved well away from its last click
/// (someone is using the desktop). CHESS_REAL_MOVES (moves to play, default 60) and CHESS_REAL_SEED (the random seed,
/// printed so a run can be repeated) tune it. The report and the GUI's stderr go to PILOT_JOB_ARTIFACTS, or to a temp
/// folder the output names, also when it stops early.</para>
/// </summary>
[Trait("Category", "GUI")]
public sealed partial class RealClickSoakTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "chess-real-clicks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Real_clicks_reach_the_board_on_time_and_apart()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only: the clicks are SendInput.");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DIR_INSPECTOR") == "1"
            && Environment.GetEnvironmentVariable("DIR_INSPECTOR_TOKEN") is { Length: > 0 },
            "GUI lane only: needs DIR_INSPECTOR=1 and DIR_INSPECTOR_TOKEN (pilot run --gui).");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CHESS_REAL_INPUT") == "1",
            "Moves the real mouse pointer: opt in with CHESS_REAL_INPUT=1, on a desktop nobody is using.");

        var ct = TestContext.Current.CancellationToken;
        var output = TestContext.Current.TestOutputHelper;
        var moves = EnvInt("CHESS_REAL_MOVES", 60);
        var seed = EnvInt("CHESS_REAL_SEED", Environment.TickCount & 0x7FFFFFFF);
        var random = new Random(seed);
        var outDir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a
            ? a
            : Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "chess-real-clicks-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"))).FullName;
        output?.WriteLine($"seed {seed}; report and GUI log in {outDir}");

        // A new game against the engine, the human White and to move.
        GameInbox.Save(_dataDir, "soak", new Game(), Side.Black, GameMode.PlayerVsComputer, "", DateTimeOffset.UtcNow);

        var exe = GuiSmokeTests.FindGuiExecutable();
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(exe),
        };
        start.Environment["CHESS_DATA_DIR"] = _dataDir;
        start.Environment["CHESS_UI_LOG"] = "1";
        start.Environment["SDLVK_FRAME_LOG"] = "1";

        var lines = new List<string>();
        using var gui = new Process { StartInfo = start };
        gui.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (lines) lines.Add(line); };
        gui.OutputDataReceived += (_, _) => { };
        var launched = Stopwatch.GetTimestamp();
        gui.Start().ShouldBeTrue();
        gui.BeginErrorReadLine();
        gui.BeginOutputReadLine();

        var clicks = new List<Click>();
        var notes = new List<string>();
        long? traceClock = null;
        string? stopped = null;
        try
        {
            var client = await GuiSmokeTests.ConnectAsync(gui, ct);
            await GuiSmokeTests.WaitForScreenAsync(client, "menu", ct);
            // Esc on the menu's first step resumes the saved game.
            await client.PressKeyAsync("Escape", ct: ct);
            var state = await GuiSmokeTests.WaitForScreenAsync(client, "game", ct);
            traceClock = state.GetProperty("traceClock").GetInt64();
            var board = BoardGeometry.From(state);
            var mouse = new RealMouse(await MainWindowAsync(gui, ct), notes);
            var games = 1;

            // Play by clicks, as a person does: the piece, then where it goes (a drag only moves pieces in setup), the
            // engine's reply, and again; a new game (F9) when one ends. Now and then the piece is clicked twice, as when
            // a first click seemed not to take, and now and then the board is clicked while the engine thinks.
            for (var m = 0; m < moves; m++)
            {
                state = await WaitForWhiteAsync(client, ct);
                if (state.GetProperty("finished").GetBoolean())
                {
                    notes.Add($"game {games} ended at ply {state.GetProperty("plyCount").GetInt32()}; F9 for a new one");
                    await client.PressKeyAsync("F9", ct: ct);
                    if (!await WaitForNewGameAsync(client, ct)) { notes.Add("F9 did not start a new game; stopped playing"); break; }
                    games++;
                    state = await WaitForWhiteAsync(client, ct);
                }
                var game = Replay(state.GetProperty("moves").GetString() ?? "");
                var before = game.PlyCount;
                // With a piece selected, a click on another own piece is an attempted move: so move the selected one.
                var move = PickMove(game, random, ParseSquare(state.GetProperty("selected").GetString()));
                if (move is null) { notes.Add("no legal move to play"); break; }

                clicks.Add(mouse.Click(clicks.Count, "piece", move.Value.From, board, random));
                if (random.NextDouble() < 0.15)
                {
                    // A second click on the selected piece selects it again.
                    Thread.Sleep(random.Next(150, 700));
                    clicks.Add(mouse.Click(clicks.Count, "piece again", move.Value.From, board, random));
                }
                Thread.Sleep(random.Next(150, 1200));
                clicks.Add(mouse.Click(clicks.Count, "target", move.Value.To, board, random));

                if (random.NextDouble() < 0.3)
                {
                    // An empty square none of White's pieces can reach, so that if the engine has already replied it
                    // selects nothing and plays nothing (with nothing selected, a click on a square that a piece can
                    // reach plays that move).
                    var after = Replay(string.Join(' ', UciMove.FormatMoves(game)) + " " + UciMove.Format(move.Value));
                    var reachable = Position.AllPositions()
                        .Where(p => after.Board[p] is var piece && piece != Piece.None && piece.Side == Side.White)
                        .SelectMany(p => after.Board.ValidMoves(after.Plies, p, Side.White))
                        .Select(a => a.To)
                        .ToHashSet();
                    var empty = Position.AllPositions().Where(p => after.Board[p] == Piece.None && !reachable.Contains(p)).ToArray();
                    if (empty.Length > 0)
                    {
                        Thread.Sleep(random.Next(30, 300));
                        clicks.Add(mouse.Click(clicks.Count, "while thinking", empty[random.Next(empty.Length)], board, random));
                    }
                }

                if (!await WaitForPlyAsync(client, before + 2, ct))
                {
                    notes.Add($"move {UciMove.Format(move.Value)} at ply {before} was not made, or the engine did not reply, within 60 s; stopped playing");
                    break;
                }
                Thread.Sleep(Gap(random));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // Stopped early (someone took the mouse, something covered the window, the GUI stalled): what was clicked so
            // far is still worth its report.
            stopped = ex.Message;
            notes.Add($"stopped early: {ex.Message}");
        }
        finally
        {
            if (!gui.HasExited)
            {
                gui.Kill(entireProcessTree: true);
                await gui.WaitForExitAsync(CancellationToken.None);
            }

            string[] log;
            lock (lines) log = [.. lines];
            await File.WriteAllLinesAsync(Path.Combine(outDir, "gui-stderr.log"), log, CancellationToken.None);
            var partial = SoakReport.Analyze(log, clicks, traceClock, launched, seed, notes);
            await File.WriteAllTextAsync(Path.Combine(outDir, "real-clicks-report.txt"), partial.Text, CancellationToken.None);
            output?.WriteLine(partial.Text);
            _report = partial;
        }

        _report!.Problems.ShouldBeEmpty($"{_report.Problems.Count} of {clicks.Count} clicks went wrong (seed {seed}); see {outDir}");
        notes.Where(n => n.Contains("not made")).ShouldBeEmpty();
        stopped.ShouldBeNull();
    }

    private SoakReport? _report;

    private static async Task<bool> WaitForNewGameAsync(InspectorClient client, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var ui = await client.DescribeUiAsync(ct);
            if (ui.TryGetProperty("appState", out var state)
                && state.TryGetProperty("plyCount", out var ply) && ply.GetInt32() == 0
                && !state.GetProperty("finished").GetBoolean())
            {
                return true;
            }
            await Task.Delay(100, ct);
        }
        return false;
    }

    private static int EnvInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    // Mostly a person's pace between clicks; now and then long enough for the loop to settle into its idle wait.
    private static int Gap(Random random) => random.NextDouble() < 0.1 ? random.Next(3000, 6000) : random.Next(150, 2000);

    private static Game Replay(string moves)
    {
        var game = new Game();
        foreach (var move in moves.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            game.TryMove(UciMove.Parse(move));
        }
        return game;
    }

    private static Position? ParseSquare(string? square)
        => square is [var f and >= 'a' and <= 'h', var r and >= '1' and <= '8']
            ? new Position(Position.AllFiles[f - 'a'], Position.AllRanks[r - '1'])
            : null;

    // Until it is White's turn, or the game is over: the engine may still be thinking, or a click made while it thought
    // may have landed after its reply.
    private static async Task<JsonElement> WaitForWhiteAsync(InspectorClient client, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            var state = await GuiSmokeTests.WaitForScreenAsync(client, "game", ct);
            if (state.GetProperty("sideToMove").GetString() == nameof(Side.White) || state.GetProperty("finished").GetBoolean())
            {
                return state;
            }
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("waited 60 s for White's turn");
            await Task.Delay(100, ct);
        }
    }

    // A legal move that needs no third click: no promotion, which asks for the piece. From the selected piece if there is one.
    private static Chess.Lib.Action? PickMove(Game game, Random random, Position? selected)
    {
        var side = game.CurrentSide;
        var candidates = Position.AllPositions()
            .Where(p => selected is null || p == selected)
            .Where(p => game.Board[p] is var piece && piece != Piece.None && piece.Side == side)
            .SelectMany(p => game.Board.ValidMoves(game.Plies, p, side))
            .Where(a => !(game.Board[a.From].PieceType == PieceType.Pawn && (a.To.Rank == Rank.R8 || a.To.Rank == Rank.R1)))
            .Where(a =>
            {
                var probe = Replay(string.Join(' ', UciMove.FormatMoves(game)));
                var result = probe.TryMove(a);
                return result.IsMove() || result.IsCapture();
            })
            .ToArray();
        return candidates.Length == 0 ? null : candidates[random.Next(candidates.Length)];
    }

    private static async Task<bool> WaitForPlyAsync(InspectorClient client, int plyCount, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var ui = await client.DescribeUiAsync(ct);
            if (ui.TryGetProperty("appState", out var state)
                && state.TryGetProperty("plyCount", out var ply)
                && (ply.GetInt32() >= plyCount || state.GetProperty("finished").GetBoolean()))
            {
                return true;
            }
            await Task.Delay(100, ct);
        }
        return false;
    }

    private static async Task<nint> MainWindowAsync(Process gui, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            gui.Refresh();
            if (gui.MainWindowHandle != 0) return gui.MainWindowHandle;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Chess.GUI has no main window");
            await Task.Delay(100, ct);
        }
    }

    /// <summary>One click as sent: where (content pixels), and when the press and release went in (Stopwatch).</summary>
    internal sealed record Click(int Id, string Phase, Position Square, int X, int Y, int UpX, int UpY, long DownAt, long UpAt)
    {
        public double HoldMs => (UpAt - DownAt) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>Where squares are, from the corners the inspector reports, whichever way the board faces.</summary>
    private readonly record struct BoardGeometry(int A1X, int A1Y, int H8X, int H8Y, int Width, int Height)
    {
        public static BoardGeometry From(JsonElement state)
        {
            var a1 = Parse(state.GetProperty("squareA1").GetString()!);
            var h8 = Parse(state.GetProperty("squareH8").GetString()!);
            return new BoardGeometry(a1[0], a1[1], h8[0], h8[1], a1[2], a1[3]);

            static int[] Parse(string s) => s.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        }

        public (int X, int Y) Centre(Position p)
        {
            var file = Position.AllFiles.IndexOf(p.File);
            var rank = Position.AllRanks.IndexOf(p.Rank);
            return ((int)Math.Round(A1X + file * (H8X - A1X) / 7.0 + Width / 2.0),
                (int)Math.Round(A1Y + rank * (H8Y - A1Y) / 7.0 + Height / 2.0));
        }
    }

    /// <summary>The real pointer, aimed only at the chess window.</summary>
    private sealed class RealMouse(nint window, List<string> notes)
    {
        // A nudge (a hand resting on the mouse, a knock on the desk) is not someone taking over; the next click puts the
        // pointer where it belongs anyway. Further than this is.
        private const int NudgePixels = 40;

        private Point? _leftAt;

        public Click Click(int id, string phase, Position square, BoardGeometry board, Random random)
        {
            var (x, y) = board.Centre(square);
            // A tap now and then (a touchpad's, or a quick finger), mostly a person's press, sometimes a slow one.
            var holdMs = random.NextDouble() switch { < 0.1 => random.Next(0, 8), < 0.85 => random.Next(40, 160), _ => random.Next(160, 400) };
            var drift = holdMs >= 40 && random.NextDouble() < 0.25;

            var previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
            try
            {
                var target = new Point { X = x, Y = y };
                ClientToScreen(window, ref target).ShouldBeTrue("ClientToScreen");
                if (_leftAt is { } left && GetCursorPos(out var now) && (now.X != left.X || now.Y != left.Y))
                {
                    if (Math.Abs(now.X - left.X) > NudgePixels || Math.Abs(now.Y - left.Y) > NudgePixels)
                    {
                        throw new InvalidOperationException($"the pointer moved from {left.X},{left.Y} to {now.X},{now.Y} since the last click: "
                            + "someone is using this desktop, so the test stops rather than click for them");
                    }
                    notes.Add($"before click {id} the pointer had been nudged from {left.X},{left.Y} to {now.X},{now.Y}");
                }
                var under = GetAncestor(WindowFromPoint(target), GaRoot);
                if (under != window)
                {
                    throw new InvalidOperationException($"something other than the chess window is under {target.X},{target.Y}; not clicking it");
                }

                long lastMoveAt;
                if (Teleport)
                {
                    // SetCursorPos: the pointer jumps, with no movement in the input stream.
                    SetCursorPos(target.X, target.Y);
                    lastMoveAt = Stopwatch.GetTimestamp();
                }
                else
                {
                    // As a mouse does: a glide of small moves through the input stream, ending on the square.
                    GetCursorPos(out var from);
                    var steps = random.Next(6, 14);
                    var stepMs = random.Next(6, 18);
                    lastMoveAt = 0;
                    for (var s = 1; s <= steps; s++)
                    {
                        var t = (double)s / steps;
                        var eased = t * t * (3 - 2 * t);
                        MoveTo((int)Math.Round(from.X + (target.X - from.X) * eased), (int)Math.Round(from.Y + (target.Y - from.Y) * eased));
                        lastMoveAt = Stopwatch.GetTimestamp();
                        if (s < steps) Thread.Sleep(stepMs);
                    }
                }
                // A person presses once the cursor is on the square, so the press waits for Windows to report it there.
                if (WaitForPointer(target, lastMoveAt, out var at) < 0)
                {
                    notes.Add($"before click {id} the pointer had not reached {target.X},{target.Y} a second after the last move; it was at {at.X},{at.Y}");
                }
                Thread.Sleep(random.Next(25, 60));
                // Where it really is (an absolute move can land a pixel off): the record says where the click was.
                GetCursorPos(out at);
                var client = at;
                ScreenToClient(window, ref client);

                var downAt = Stopwatch.GetTimestamp();
                Send(MouseLeftDown);
                var up = client;
                if (drift)
                {
                    Wait(downAt, holdMs / 2.0);
                    if (Teleport) SetCursorPos(at.X + 2, at.Y); else MoveTo(at.X + 2, at.Y);
                    up = new Point { X = client.X + 2, Y = client.Y };
                }
                Wait(downAt, holdMs);
                var upAt = Stopwatch.GetTimestamp();
                Send(MouseLeftUp);

                _leftAt = new Point { X = at.X + (up.X - client.X), Y = at.Y };
                return new Click(id, phase, square, client.X, client.Y, up.X, up.Y, downAt, upAt);
            }
            finally
            {
                SetThreadDpiAwarenessContext(previous);
            }
        }

        // Milliseconds from the last move until Windows reports the pointer on the target (within a pixel, the absolute
        // move's rounding), or -1 if it has not got there within a second.
        private static double WaitForPointer(Point target, long lastMoveAt, out Point at)
        {
            var deadline = lastMoveAt + Stopwatch.Frequency;
            while (true)
            {
                GetCursorPos(out at);
                var now = Stopwatch.GetTimestamp();
                if (Math.Abs(at.X - target.X) <= 1 && Math.Abs(at.Y - target.Y) <= 1) return (now - lastMoveAt) * 1000.0 / Stopwatch.Frequency;
                if (now >= deadline) return -1;
                Thread.Yield();
            }
        }

        // Sleep most of the way and spin the rest: Sleep alone rounds to the timer's tick.
        private static void Wait(long from, double ms)
        {
            var until = from + (long)(ms * Stopwatch.Frequency / 1000.0);
            while (Stopwatch.GetTimestamp() < until)
            {
                var left = (until - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                if (left > 3) Thread.Sleep((int)left - 2);
                else Thread.SpinWait(50);
            }
        }

        // CHESS_REAL_TELEPORT=1 jumps the pointer (SetCursorPos) instead of gliding it. SDL places a press where its last
        // motion left the pointer, and a jump can reach the press before any motion does, so the press lands on the
        // square the pointer came from: a dependable way to show that, if not what a mouse does.
        private static readonly bool Teleport = Environment.GetEnvironmentVariable("CHESS_REAL_TELEPORT") == "1";

        private static void Send(uint flags, int dx = 0, int dy = 0)
        {
            var input = new Input { Type = InputMouse, Mouse = new MouseInput { Dx = dx, Dy = dy, Flags = flags } };
            SendInput(1, [input], Marshal.SizeOf<Input>()).ShouldBe(1u, $"SendInput failed: {Marshal.GetLastWin32Error()}");
        }

        // An absolute move in the input stream: 0 to 65535 across the whole virtual desktop.
        private static void MoveTo(int x, int y)
        {
            var left = GetSystemMetrics(SmXVirtualScreen);
            var top = GetSystemMetrics(SmYVirtualScreen);
            var width = GetSystemMetrics(SmCxVirtualScreen);
            var height = GetSystemMetrics(SmCyVirtualScreen);
            Send(MouseMove | MouseAbsolute | MouseVirtualDesk,
                (int)Math.Round((x - left) * 65535.0 / (width - 1)),
                (int)Math.Round((y - top) * 65535.0 / (height - 1)));
        }

        private const uint InputMouse = 0, MouseMove = 0x0001, MouseLeftDown = 0x0002, MouseLeftUp = 0x0004;
        private const uint MouseVirtualDesk = 0x4000, MouseAbsolute = 0x8000, GaRoot = 2;
        private const int SmXVirtualScreen = 76, SmYVirtualScreen = 77, SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;
        private static readonly nint PerMonitorAwareV2 = -4;

        [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public nuint ExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        private struct Input { [FieldOffset(0)] public uint Type; [FieldOffset(8)] public MouseInput Mouse; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(nint window, ref Point point);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
        [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    }

    /// <summary>
    /// What became of each click, stage by stage, from the GUI's trace. Times are on the trace's timeline: milliseconds
    /// since its clock started, which the test's own Stopwatch readings are moved onto.
    /// </summary>
    internal sealed partial class SoakReport
    {
        // A press or release that took longer than this from SendInput to the game's queue is late. The loop pumps at
        // least every 16 ms even when idle, and wakes at once for input, so a healthy click takes a few.
        private const double LateMs = 50;

        public List<string> Problems { get; } = [];
        public string Text { get; private set; } = "";

        // Note: what the win line flags (made by a pen or touch, one SDL will ignore). Move: what it says of the last
        // WM_MOUSEMOVE before it, which explains a press that reached the game somewhere else.
        private sealed record Seen(double At, int X, int Y, int AgeMs, string Note, int Line, string Move = "");

        [GeneratedRegex(@"^\[ui\s+([\d.]+) T\d+\s*\] win WM_LBUTTON(DOWN|DBLCLK|UP) at (-?\d+),(-?\d+) .*taken (-?\d+) ms after its message time(.*)$")]
        private static partial Regex WinLine();

        [GeneratedRegex(@"^\[ui\s+([\d.]+) T\d+\s*\] input queued Mouse(Down|Up) \{ X = (-?\d+), Y = (-?\d+)")]
        private static partial Regex QueuedLine();

        [GeneratedRegex(@"^\[ui\s+([\d.]+) T\d+\s*\] frame 1:")]
        private static partial Regex FirstFrameLine();

        [GeneratedRegex(@"^\[SdlEventLoop\] frame 1 \(window \d+\): ([\d.]+)ms")]
        private static partial Regex FirstFrameCost();

        public static SoakReport Analyze(string[] log, IReadOnlyList<Click> clicks, long? traceClock, long launched, int seed, IReadOnlyList<string> notes)
        {
            var winDown = new List<Seen>();
            var winUp = new List<Seen>();
            var queuedDown = new List<Seen>();
            var queuedUp = new List<Seen>();
            double? firstFrameAt = null, firstFrameCost = null;
            for (var i = 0; i < log.Length; i++)
            {
                if (WinLine().Match(log[i]) is { Success: true } w)
                {
                    var rest = w.Groups[6].Value.Split(';', 2);
                    var seen = new Seen(Ms(w.Groups[1]), Int(w.Groups[3]), Int(w.Groups[4]), Int(w.Groups[5]), rest[0].Trim(' ', ','), i,
                        rest.Length > 1 ? rest[1].Trim() : "");
                    (w.Groups[2].Value == "UP" ? winUp : winDown).Add(seen);
                }
                else if (QueuedLine().Match(log[i]) is { Success: true } q)
                {
                    (q.Groups[2].Value == "Up" ? queuedUp : queuedDown).Add(new Seen(Ms(q.Groups[1]), Int(q.Groups[3]), Int(q.Groups[4]), 0, "", i));
                }
                else if (firstFrameAt is null && FirstFrameLine().Match(log[i]) is { Success: true } f)
                {
                    firstFrameAt = Ms(f.Groups[1]);
                }
                else if (firstFrameCost is null && FirstFrameCost().Match(log[i]) is { Success: true } c)
                {
                    firstFrameCost = double.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture);
                }
            }

            double OnTrace(long stamp) => (stamp - (traceClock ?? 0)) * 1000.0 / Stopwatch.Frequency;

            var report = new SoakReport();
            var text = new StringBuilder();
            text.AppendLine($"Real-click soak, seed {seed}: {clicks.Count} clicks.");
            if (traceClock is null)
            {
                report.Problems.Add("the GUI never reached a game, so nothing was clicked");
            }
            if (firstFrameAt is { } at && firstFrameCost is { } cost)
            {
                text.AppendLine($"Start-up: the first frame began {at - OnTrace(launched):F0} ms after launch and took {cost:F0} ms, "
                    + $"so the window showed nothing for about {at + cost - OnTrace(launched):F0} ms.");
            }
            foreach (var note in notes) text.AppendLine($"Note: {note}");

            var endToEnd = new Dictionary<string, List<double>>();
            var usedWinDown = new HashSet<Seen>();
            var usedWinUp = new HashSet<Seen>();
            var usedQueuedDown = new HashSet<Seen>();
            var usedQueuedUp = new HashSet<Seen>();
            var detail = new StringBuilder();
            foreach (var click in clicks)
            {
                var down = OnTrace(click.DownAt);
                var up = OnTrace(click.UpAt);
                var wd = Next(winDown, usedWinDown, down, click.X, click.Y);
                var wu = Next(winUp, usedWinUp, up, click.UpX, click.UpY);
                var qd = Next(queuedDown, usedQueuedDown, down, click.X, click.Y);
                var qu = Next(queuedUp, usedQueuedUp, up, click.UpX, click.UpY);

                var problems = new List<string>();
                // Not where it was sent but at the same moment: the game got it somewhere else.
                var strayDown = qd is null && wd is not null ? Stray(queuedDown, usedQueuedDown, wd.At) : null;
                var strayUp = qu is null && wu is not null ? Stray(queuedUp, usedQueuedUp, wu.At) : null;
                Stage("press", down, wd, qd, strayDown, problems);
                Stage("release", up, wu, qu, strayUp, problems);
                if (qd is not null && qu is not null && click.HoldMs >= 30 && qu.At - qd.At < click.HoldMs / 3)
                {
                    problems.Add($"press and release reached the game {qu.At - qd.At:F1} ms apart, held {click.HoldMs:F0} ms: they arrived together");
                }
                if (qd is not null)
                {
                    (endToEnd.TryGetValue(click.Phase, out var list) ? list : endToEnd[click.Phase] = []).Add(qd.At - down);
                }

                if (problems.Count == 0) continue;
                var what = $"click {click.Id} ({click.Phase}, {click.Square} at {click.X},{click.Y}, held {click.HoldMs:F0} ms, sent at {down:F1} ms): {string.Join("; ", problems)}";
                report.Problems.Add(what);
                detail.AppendLine(what);
                var from = new[] { wd?.Line, qd?.Line }.Where(l => l is not null).Select(l => l!.Value).DefaultIfEmpty(Nearest(log, down)).Min();
                foreach (var line in log.Skip(Math.Max(0, from - 4)).Take(16)) detail.AppendLine("    " + line);
            }

            text.AppendLine();
            text.AppendLine("Press, SendInput to the game's queue (ms):");
            foreach (var (phase, values) in endToEnd)
            {
                values.Sort();
                text.AppendLine($"  {phase,-15} n={values.Count,4}  median {Pct(values, 0.5):F1}  p95 {Pct(values, 0.95):F1}  max {values[^1]:F1}");
            }
            text.AppendLine();
            text.AppendLine(report.Problems.Count == 0 ? "Every press and release arrived, on time and apart." : $"{report.Problems.Count} clicks went wrong:");
            text.Append(detail);
            report.Text = text.ToString();
            return report;
        }

        // A stage at a time: SendInput, then SDL's pump taking it from Windows ("win"), then the game's queue.
        private static void Stage(string what, double sent, Seen? win, Seen? queued, Seen? stray, List<string> problems)
        {
            if (win is null)
            {
                problems.Add(queued is null
                    ? $"the {what} never reached SDL's pump or the game"
                    : $"the {what} reached the game but no win line was seen for it (did the trace start?)");
                return;
            }
            if (win.Note.Length > 0) problems.Add($"the {what}: {win.Note}");
            if (win.At - sent > LateMs)
            {
                problems.Add($"the {what} reached SDL's pump {win.At - sent:F0} ms after it was sent ({win.AgeMs} ms after Windows stamped it): "
                    + (win.AgeMs > LateMs ? "it waited in this window's queue" : "Windows stamped it late"));
            }
            if (queued is null && stray is not null)
            {
                problems.Add($"the game got the {what} at {stray.X},{stray.Y}, not at {win.X},{win.Y} where Windows said it was"
                    + (win.Move.Length > 0 ? $" ({win.Move})" : ""));
            }
            else if (queued is null)
            {
                problems.Add($"SDL took the {what} from Windows at {win.At:F1} ms and the game never got it");
            }
            else if (queued.At - win.At > LateMs)
            {
                problems.Add($"the {what} took {queued.At - win.At:F0} ms from SDL's pump to the game");
            }
        }

        // The first unclaimed sighting at or after the send (allowing the tick the trace rounds to), within two seconds,
        // within a few pixels of where the click was.
        private static Seen? Next(List<Seen> seen, HashSet<Seen> used, double sent, int x, int y)
        {
            foreach (var s in seen)
            {
                if (s.At < sent - 2 || used.Contains(s)) continue;
                if (s.At > sent + 2000) break;
                if (Math.Abs(s.X - x) > 3 || Math.Abs(s.Y - y) > 3) continue;
                used.Add(s);
                return s;
            }
            return null;
        }

        // An unclaimed sighting in the game's queue right after SDL took the message, wherever it was.
        private static Seen? Stray(List<Seen> seen, HashSet<Seen> used, double at)
        {
            var stray = seen.FirstOrDefault(s => !used.Contains(s) && s.At >= at - 1 && s.At <= at + 50);
            if (stray is not null) used.Add(stray);
            return stray;
        }

        private static int Nearest(string[] log, double at)
        {
            var trace = new Regex(@"^\[ui\s+([\d.]+) ");
            for (var i = 0; i < log.Length; i++)
            {
                if (trace.Match(log[i]) is { Success: true } m && Ms(m.Groups[1]) >= at) return i;
            }
            return log.Length;
        }

        private static double Pct(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(p * sorted.Count))];
        private static double Ms(Group g) => double.Parse(g.Value, CultureInfo.InvariantCulture);
        private static int Int(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
    }
}
