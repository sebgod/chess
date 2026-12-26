using Chess.Lib;
using Shouldly;
using Xunit;

namespace Chess.Tests.Lan;

/// <summary>A name that comes from another player, as the lobbies show it.</summary>
public class PlayerNameTests
{
    [Theory]
    [InlineData("Alice Smith", "Alice Smith")]
    [InlineData("  Bob ", "Bob")]
    [InlineData("møøse 🐴", "møøse 🐴")]
    [InlineData("👩‍👩‍👧 family", "👩‍👩‍👧 family")] // held together by joiners, which stay
    [InlineData("שלום", "שלום")]
    [InlineData("\u001b[2J\u001b[31mBob\a", "[2J [31mBob")]
    [InlineData("Bob\r\nCarol\u2028Dave\tEve", "Bob  Carol Dave Eve")]
    [InlineData("Bob\u009b31m", "Bob 31m")]
    [InlineData("Bob \u202eevas\u2069", "Bob  evas")]
    [InlineData("", "Player")]
    [InlineData("   ", "Player")]
    [InlineData("\u001b\u0007", "Player")]
    [InlineData("\u200b", "Player")] // zero width, and no whitespace to .NET
    [InlineData("\u2060\ufeff\u00ad", "Player")]
    [InlineData("\u3164\u2800", "Player")] // a letter and a symbol that are drawn blank
    [InlineData("\u0301\ufe0f", "Player")] // accents with nothing under them
    [InlineData(null, "Player")]
    public void ANameIsShownOnOneLineAndWithoutWhatATerminalWouldActOn(string? given, string shown) =>
        PlayerName.Shown(given).ShouldBe(shown);

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("\u200b")]
    public void AScreenMayCallSomebodyWithoutANameSomethingElse(string? given) =>
        PlayerName.Shown(given, "Someone").ShouldBe("Someone");

    [Fact]
    public void ALongNameIsCutBetweenCharactersAndNotWithinOne()
    {
        var shown = PlayerName.Shown(string.Concat(Enumerable.Repeat("👩‍👩‍👧", 60)));

        shown.ShouldBe(string.Concat(Enumerable.Repeat("👩‍👩‍👧", PlayerName.MaxLength)) + "…");
    }

    [Theory]
    [InlineData("e", "\u0301")]      // a letter with accents without end
    [InlineData("👩", "\u200d👩")] // emoji joined without end
    public void OneCharacterWithoutEndIsNotShownWhole(string start, string more)
    {
        var endless = start + string.Concat(Enumerable.Repeat(more, 20_000));

        PlayerName.Shown(endless).ShouldBe("Player");
        PlayerName.Shown("Bob " + endless).ShouldBe("Bob …");
    }

    [Fact]
    public void ANameOfFewLongCharactersIsCutBetweenThem()
    {
        var accented = "e" + new string('\u0301', 99);

        PlayerName.Shown(string.Concat(Enumerable.Repeat(accented, 10)))
            .ShouldBe(string.Concat(Enumerable.Repeat(accented, PlayerName.MaxChars / accented.Length)) + "…");
    }
}
