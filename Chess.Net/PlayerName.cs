using System.Globalization;
using System.Text;

namespace Chess.Net;

/// <summary>
/// A name that another player gave, as a screen shows it. It comes over the network as whoever is there
/// typed it, and a terminal acts on some characters instead of printing them.
/// </summary>
public static class PlayerName
{
    /// <summary>What somebody without a name is called.</summary>
    public const string Nobody = "Player";

    /// <summary>The longest name that is shown, in characters as a reader counts them.</summary>
    public const int MaxLength = 40;

    /// <summary>
    /// <paramref name="name"/> on one line: without control characters, line ends and those that turn the
    /// writing direction, and cut at <see cref="MaxLength"/>. <see cref="Nobody"/> when nothing is left.
    /// </summary>
    public static string Shown(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Nobody;

        var shown = new StringBuilder();
        var length = 0;
        // By what a reader sees as one character, so that an emoji or an accent is never cut in half.
        for (var elements = StringInfo.GetTextElementEnumerator(name.Trim()); elements.MoveNext();)
        {
            if (length++ == MaxLength)
            {
                shown.Append('…');
                break;
            }
            foreach (var rune in elements.GetTextElement().EnumerateRunes())
            {
                shown.Append(IsPlain(rune) ? rune.ToString() : " ");
            }
        }
        return string.IsNullOrWhiteSpace(shown.ToString()) ? Nobody : shown.ToString().Trim();
    }

    // The joiners inside an emoji are format characters too, and stay.
    private static bool IsPlain(Rune rune) => Rune.GetUnicodeCategory(rune) is not
        (UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && rune.Value is not (0x061C or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069));
}
