using Chess.Lib;
using Chess.Net;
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
    [InlineData(null, "Player")]
    public void ANameIsShownOnOneLineAndWithoutWhatATerminalWouldActOn(string? given, string shown) =>
        PlayerName.Shown(given).ShouldBe(shown);

    [Fact]
    public void ALongNameIsCutBetweenCharactersAndNotWithinOne()
    {
        var shown = PlayerName.Shown(string.Concat(Enumerable.Repeat("👩‍👩‍👧", 60)));

        shown.ShouldBe(string.Concat(Enumerable.Repeat("👩‍👩‍👧", PlayerName.MaxLength)) + "…");
    }
}
