using Chess.Console;
using Chess.Lib;
using Chess.Lib.UI;
using Chess.Net;
using Chess.UCI;
using DIR.Lib;
using Console.Lib;
using SharpAstro.Raster;
using System.CommandLine;

using File = Chess.Lib.File;

var noColorOption = new Option<bool>("--no-color")
{
    Description = "Force ASCII display (no Sixel graphics)"
};

var modeOption = new Option<string>("--mode", "-m")
{
    Description = "Game mode: pvp, pvc, or custom"
};
modeOption.AcceptOnlyFromAmong("pvp", "pvc", "custom");

var sideOption = new Option<string>("--side", "-s")
{
    Description = "Side to play as: white or black (required for pvc/custom)"
};
sideOption.AcceptOnlyFromAmong("white", "black");

var boardOption = new Option<string>("--board", "-b")
{
    Description = "Starting board for custom mode: empty or standard",
    DefaultValueFactory = _ => "standard"
};
boardOption.AcceptOnlyFromAmong("empty", "standard");

var renderFenOption = new Option<string?>("--render-fen")
{
    Description = "Render a FEN position as Sixel to stdout and exit"
};

var renderSizeOption = new Option<uint>("--render-size")
{
    Description = "Pixel size for --render-fen output (default: 480)",
    DefaultValueFactory = _ => 480
};

var linkOption = new Option<string?>("--link")
{
    Description = "Open a correspondence game link (a sebgod.github.io/chess URL, a chess:// one, or a bare '#g=...' fragment)"
};

var renderMoveOption = new Option<string?>("--move")
{
    Description = "UCI move to display as arrow overlay (e.g. 'e2e4')"
};

var rootCommand = new RootCommand("Terminal chess game with Sixel graphics")
{
    noColorOption,
    modeOption,
    sideOption,
    boardOption,
    renderFenOption,
    renderSizeOption,
    renderMoveOption,
    linkOption
};

rootCommand.Validators.Add(result =>
{
    string? mode;
    try { mode = result.GetValue(modeOption); }
    catch { return; } // AcceptOnlyFromAmong handles invalid values

    if (mode is "pvc" or "custom" && result.GetValue(sideOption) is null)
    {
        result.AddError("--side is required when --mode is 'pvc' or 'custom'.");
    }
});

// The action returns Task, not Task<int>, and InvokeAsync's own result becomes the process exit code
// -- so Environment.ExitCode set inside the action is overwritten. A failure that reports itself and
// still exits 0 is invisible to anything scripting this.
var exitCode = 0;

rootCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var renderFen = parseResult.GetValue(renderFenOption);
    if (renderFen is not null)
    {
        var size = parseResult.GetValue(renderSizeOption);
        var board = string.Equals(renderFen, "startpos", StringComparison.OrdinalIgnoreCase)
            ? Board.StandardBoard
            : Board.FromFenPlacement(renderFen);

        var game = new Game(board, Side.White, []);
        var renderer = new SixelRgbaImageRenderer(size, size);
        var ui = new GameUI(game, size, size,
            mainFontColor: GameUI.PlainFontColor,
            backgroundColor: GameUI.PlainBackgroundColor);

        // Parse optional --move for arrow overlay
        var moveArg = parseResult.GetValue(renderMoveOption);
        if (moveArg is { Length: 4 or 5 })
        {
            var fromFile = (File)(moveArg[0] - 'a');
            var fromRank = (Rank)(moveArg[1] - '1');
            var toFile = (File)(moveArg[2] - 'a');
            var toRank = (Rank)(moveArg[3] - '1');
            var from = new Position(fromFile, fromRank);
            var to = new Position(toFile, toRank);
            var targetPiece = board[to];
            var isCapture = targetPiece != Piece.None;
            ui.ExplicitArrow = (from, to, isCapture);
        }

        var clip = new RectInt(((int)size, (int)size), PointInt.Origin);
        ui.Render<RgbaImage, SixelRgbaImageRenderer>(renderer, clip);

        using var stdout = System.Console.OpenStandardOutput();
        renderer.EncodeSixel(stdout);
        stdout.WriteByte((byte)'\n');

        renderer.Dispose();
        return;
    }

    var timeProvider = TimeProvider.System;
    await using var terminal = new VirtualTerminal();
    await terminal.InitAsync();

    var imageCapability = parseResult.GetValue(noColorOption)
        ? ImageDisplayCapability.NoColor
        : terminal.ImageDisplayCapability;

    if (imageCapability is ImageDisplayCapability.Sixel)
    {
        terminal.EnterAlternateScreen();
    }

    // The debug inspector: a loopback command server that can read this terminal's screen as TEXT and inject
    // keys and clicks, so the TUI can be driven and asserted without a person at the keyboard. Console.Lib's, in
    // every build: it listens only when the process is started with DIR_INSPECTOR=1 and DIR_INSPECTOR_TOKEN (the
    // same opt-in as Chess.GUI's), and is otherwise inert, with Port -1 and Pump a no-op.
    //
    // Enabling the cell buffer is what gives it a screen to report: buffered writes go through the diff, so
    // the FRONT buffer is the record of what was actually emitted. Only then, so a normal run writes directly.
    var inspector = ConsoleDebugInspector.Attach("Chess.Console", terminal, InspectorHooks.AppState);
    if (inspector.Port >= 0)
    {
        terminal.EnableCellBuffer();
        InspectorHooks.Instance = inspector;
    }

    // Play by Link: the courier the console did not have. Shared across restarts because a received
    // link ENDS one session and starts the next -- the game it decodes cannot be installed into the
    // session that was running when the key was pressed.
    var link = new LinkPlay(terminal);

    if (parseResult.GetValue(linkOption) is { } linkArg)
    {
        var decoded = GameLinkCodec.TryDecode(linkArg, out var linkGame, out var linkError);
        if (decoded is not GameLinkResult.Ok)
        {
            await System.Console.Error.WriteLineAsync(decoded is GameLinkResult.NoLink
                ? "--link doesn't look like a game link (it needs a '#g=' part)."
                : $"--link is not a valid game: {linkError}");
            exitCode = 1;
            return;
        }

        link.Pending = linkGame;
    }

    // The game just played, for the board the next menu is drawn over (#84); a fresh board before the first.
    Game? lastGame = null;
    IGameDisplay? lastDisplay = null;

    IGameDisplay NewDisplay()
    {
        var display = imageCapability is ImageDisplayCapability.Sixel
            ? (IGameDisplay)new SixelGameDisplay(terminal)
            : new AsciiDisplay(terminal);
        // So a copied link, or a refused one, can say so in the status bar.
        link.Display = display as IConsoleStatusDisplay;
        lastDisplay = display;
        return display;
    }

    // The board behind the menu's panel. Only on the alternate screen, where the menu is a card; the inline menu
    // prints its lines below whatever is there.
    void DrawBackdrop()
    {
        if (!terminal.IsAlternateScreen) return;
        // A clear first: the board is a Sixel image, which writes no cells, so the last card's border cells would
        // survive under it and show around a smaller card on the next step.
        terminal.Clear();
        var game = lastGame ?? new Game();
        // Not NewDisplay: the backdrop is drawn and dropped, and must not become the link's or the last game's display.
        using var backdrop = imageCapability is ImageDisplayCapability.Sixel
            ? (IGameDisplay)new SixelGameDisplay(terminal)
            : new AsciiDisplay(terminal);
        backdrop.ResetGame(game);
        backdrop.RenderInitial(game);
    }

    var restart = true;
    while (restart && !cancellationToken.IsCancellationRequested)
    {
        GameMode gameMode;
        Side computerSide;
        Side sideToMove;
        var difficulty = Difficulty.Normal;

        // "Receiving a link means it is your turn" -- so the local side is whoever is to move in the
        // decoded position, and GameSession states that rule once for all three front-ends.
        Game? resumeGame = null;
        var modeArg = parseResult.GetValue(modeOption);

        if (link.Pending is { } received)
        {
            gameMode = GameMode.PlayByLink;
            computerSide = GameSession.CorrespondentSideFor(received);
            sideToMove = Side.White;
            resumeGame = received;
            link.Pending = null;
        }
        else if (modeArg is null)
        {
            var startupMenu = new StartupMenu(terminal, timeProvider, DrawBackdrop);
            (gameMode, computerSide, sideToMove, difficulty) = await startupMenu.ShowAsync(cancellationToken);
        }
        else
        {
            var sideArg = parseResult.GetValue(sideOption);
            var boardArg = parseResult.GetValue(boardOption);

            gameMode = modeArg switch
            {
                "pvp" => GameMode.PlayerVsPlayer,
                "pvc" => GameMode.PlayerVsComputer,
                "custom" when boardArg == "empty" => GameMode.CustomGameEmpty,
                "custom" when boardArg != "empty" => GameMode.CustomGameStandardBoard,
                _ => throw new InvalidOperationException()
            };

            computerSide = gameMode is GameMode.PlayerVsPlayer
                ? Side.None
                : (sideArg == "white" ? Side.Black : Side.White);

            sideToMove = Side.White; // TODO: add --side-to-move CLI option for custom mode
        }

        // Network game: run the LAN lobby to discover + connect a peer, then play them over the
        // socket. A null session means the user backed out of the lobby -> reshow the menu.
        NetworkSession? netSession = null;
        if (gameMode is GameMode.NetworkGame)
        {
            var lanDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SharpAstro.Chess");
            var preferredColor = computerSide == Side.White ? Side.Black : Side.White;
            netSession = await new ConsoleLanLobby(terminal, timeProvider, lanDir, preferredColor, DrawBackdrop)
                .ShowAsync(cancellationToken);
            if (netSession is null) { restart = true; continue; }
        }

        Func<IGameDisplay> displayFactory = NewDisplay;

        GameLoop gameLoop;
        if (netSession is { } session)
        {
            (gameLoop, computerSide, sideToMove) = NetworkGame.CreateLoop(
                timeProvider, displayFactory, () => new HumanPlayer(terminal), session);
        }
        else
        {
            gameLoop = new GameLoop(
                timeProvider,
                displayFactory,
                () => new HumanPlayer(terminal, link),
                (cs, tp) => new UciPlayer(UciPlayer.DefaultEnginePath, cs, tp, difficulty)
            );
        }

        restart = await gameLoop.RunAsync(gameMode, computerSide, sideToMove, cancellationToken, resumeGame);
        lastGame = lastDisplay?.UI.Game ?? lastGame;

        // Ctrl+O during a game ends the session and lands here, which is the only place a link can
        // become the next one. Cancelling the prompt simply falls through to the menu.
        if (link.PasteRequested)
        {
            link.PasteRequested = false;
            link.Pending = await new ConsoleLinkPrompt(terminal, timeProvider).ShowAsync(cancellationToken);
            restart = true;
        }
    }
});

var parseExitCode = await rootCommand.Parse(args).InvokeAsync();
return parseExitCode != 0 ? parseExitCode : exitCode;
