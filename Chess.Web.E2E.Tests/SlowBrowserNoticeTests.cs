using System.Collections.Concurrent;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Chess.Web.E2E.Tests;

/// <summary>
/// The notice for a browser that runs WebAssembly slowly, or not at all.
///
/// <para>Edge runs WebAssembly without its compiler while "Enhance your security on the web" applies to a site, which no
/// page can switch off, and the engine then searches fifteen to thirty times slower. Play.razor judges its first searches
/// (<c>JudgeTheSearchesAsync</c>) and WebGl.Renderer's <c>slow-browser-notice.js</c> says so, in Edge only. A browser with
/// no WebAssembly cannot start .NET, so index.html loads the same module to say that.</para>
///
/// <para>The first two tests run on any build. The other two need the build the deploy serves, compiled ahead of time,
/// because an interpreted one is slow in every browser and never judged. They skip unless <c>CHESS_WEB_AOT=1</c>; the
/// README has the commands.</para>
/// </summary>
[Collection(ChessWebCollection.Name)]
public sealed class SlowBrowserNoticeTests(ChessWebFixture fixture, ITestOutputHelper output)
{
    private const string EdgeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0";
    private const string OtherUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36";

    private const float BootTimeout = 60_000;
    // A Normal reply took 6 to 15 s in an interpreting Edge on the development machine.
    private const float InterpretedReplyTimeout = 90_000;

    // What BrowserSpeedCheck.ShowNoticeAsync calls.
    private const string ShowNotice = """
        async () => (await import(new URL("_content/SharpAstro.WebGl/slow-browser-notice.js", document.baseURI).href))
            .showSlowNotice("The chess engine took 2.5 s to find its move", 21.7, "chess.slowBrowserNotice")
        """;

    private static ILocator Notice(IPage page) => page.Locator("#slow-browser-notice");

    [Fact]
    public async Task ABrowserWithNoWebAssembly_IsToldTheSiteCannotRun()
    {
        var page = await fixture.NewPageAsync();
        await page.AddInitScriptAsync("delete globalThis.WebAssembly;");

        await page.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

        await Expect(Notice(page)).ToContainTextAsync("This browser has WebAssembly switched off, so the site cannot run.");
        await Expect(Notice(page).GetByRole(AriaRole.Button)).ToHaveCountAsync(0); // dismissed, it would leave a blank page
        // Nothing is loading, so nothing says it is.
        await Expect(page.GetByText("Loading the chess engine")).ToBeHiddenAsync();
        await Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
    }

    [Fact]
    public async Task OnlyEdgeIsTold_AndADismissalIsRemembered()
    {
        var other = await OpenAsAsync(OtherUserAgent);
        Assert.False(await other.EvaluateAsync<bool>(ShowNotice));
        await Expect(Notice(other)).ToHaveCountAsync(0);

        var edge = await OpenAsAsync(EdgeUserAgent);
        await Expect(Notice(edge)).ToHaveCountAsync(0);
        Assert.True(await edge.EvaluateAsync<bool>(ShowNotice));
        await Expect(Notice(edge)).ToBeVisibleAsync();
        await Expect(Notice(edge)).ToContainTextAsync(
            "The chess engine took 2.5 s to find its move, about 22 times what this computer should take");
        await Expect(Notice(edge)).ToContainTextAsync("\"Enhance your security on the web\"");

        await Notice(edge).GetByRole(AriaRole.Button, new() { Name = "Dismiss" }).ClickAsync();
        await Expect(Notice(edge)).ToBeHiddenAsync();

        await edge.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        Assert.False(await edge.EvaluateAsync<bool>(ShowNotice));
        await Expect(Notice(edge)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task ABrowserThatCompiles_IsJudgedAsExpected_AndToldNothing()
    {
        SkipUnlessCompiledAheadOfTime();

        // As Edge, so that only the judgement keeps the notice away.
        var page = await OpenAsAsync(EdgeUserAgent);
        var judged = await PlayOneMoveAsync(page, BootTimeout);

        Assert.Contains("as expected", judged);
        await Expect(Notice(page)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task AnInterpretingEdge_IsToldWhatToChange()
    {
        SkipUnlessCompiledAheadOfTime();

        using var playwright = await Playwright.CreateAsync();
        IBrowser browser;
        try
        {
            // Edge's own interpreter, the one the setting switches to. Playwright's Chromium takes the flag and compiles
            // all the same.
            browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "msedge",
                Args = ["--js-flags=--wasm-jitless"],
            });
        }
        catch (PlaywrightException ex)
        {
            Assert.Skip($"Edge is not installed here: {ex.Message.Split('\n')[0]}");
            return;
        }

        await using (browser)
        {
            var page = await browser.NewPageAsync();
            await page.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            var judged = await PlayOneMoveAsync(page, InterpretedReplyTimeout);

            Assert.Contains(", slow (", judged);
            await Expect(Notice(page)).ToContainTextAsync("Edge is running the site with its WebAssembly compiler switched off");
            if (Environment.GetEnvironmentVariable("CHESS_E2E_SHOTS") is { Length: > 0 } shots)
            {
                Directory.CreateDirectory(shots);
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(shots, "slow-browser-notice.png") });
            }
        }
    }

    private static void SkipUnlessCompiledAheadOfTime() => Assert.SkipUnless(
        Environment.GetEnvironmentVariable("CHESS_WEB_AOT") == "1",
        "needs the published build: set CHESS_WEB_AOT=1 and point CHESS_WEB_BASEURL at one (see the README)");

    private async Task<IPage> OpenAsAsync(string userAgent)
    {
        var context = await fixture.Browser.NewContextAsync(new BrowserNewContextOptions { UserAgent = userAgent });
        var page = await context.NewPageAsync();
        await page.GotoAsync(fixture.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        return page;
    }

    // One move as White against Normal, whose reply is enough to judge by itself. Returns the page's verdict line.
    private async Task<string> PlayOneMoveAsync(IPage page, float replyTimeout)
    {
        var lines = new ConcurrentQueue<string>();
        page.Console += (_, message) => lines.Enqueue(message.Text);
        await Expect(page.Locator(".status")).ToContainTextAsync("Choose how you'd like to play", new() { Timeout = BootTimeout });

        await page.Locator("#board").FocusAsync();
        // Player vs Computer, as White, Normal; then e2e4.
        foreach (var key in new[] { "2", "1", "2", "e", "2", "e", "4" })
        {
            await page.Keyboard.PressAsync(key);
            await page.WaitForTimeoutAsync(200);
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(replyTimeout);
        while (DateTime.UtcNow < deadline)
        {
            if (lines.FirstOrDefault(static l => l.Contains("times what this computer should take")) is { } judged)
            {
                output.WriteLine(judged);
                return judged;
            }
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        Assert.Fail($"The search was not judged within {replyTimeout / 1000:F0} s. Console:\n{string.Join('\n', lines)}");
        return "";
    }
}
