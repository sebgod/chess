using System.Globalization;
using System.Text;

namespace Chess.Lib;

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
    /// The longest name in <see langword="char"/>s. One character as a reader counts them has no size
    /// limit of its own: a letter takes any number of accents, and emoji any number of joiners.
    /// </summary>
    public const int MaxChars = 400;

    /// <summary>
    /// <paramref name="name"/> on one line: without control characters, line ends and those that turn the
    /// writing direction, and cut at <see cref="MaxLength"/> or <see cref="MaxChars"/>, whichever comes
    /// first. <paramref name="nobody"/> when nothing that can be seen is left.
    /// </summary>
    public static string Shown(string? name, string nobody = Nobody)
    {
        if (string.IsNullOrWhiteSpace(name)) return nobody;

        var shown = new StringBuilder();
        var length = 0;
        var visible = false;
        // By what a reader sees as one character, so that an emoji or an accent is never cut in half.
        for (var elements = StringInfo.GetTextElementEnumerator(name.Trim()); elements.MoveNext();)
        {
            var element = elements.GetTextElement();
            if (length++ == MaxLength || shown.Length + element.Length > MaxChars)
            {
                shown.Append('…');
                break;
            }
            foreach (var rune in element.EnumerateRunes())
            {
                shown.Append(IsPlain(rune) ? rune.ToString() : " ");
                visible |= IsVisible(rune);
            }
        }
        return visible ? shown.ToString().Trim() : nobody;
    }

    // Whether the rune puts something on the screen by itself. Zero-width characters, accents with
    // nothing under them and the blank letters do not.
    private static bool IsVisible(Rune rune) => !Rune.IsWhiteSpace(rune)
        && Rune.GetUnicodeCategory(rune) is not
            (UnicodeCategory.Control or UnicodeCategory.Format or
             UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
        && rune.Value is not (0x115F or 0x1160 or 0x2800 or 0x3164 or 0xFFA0);

    // The joiners inside an emoji are format characters too, and stay.
    private static bool IsPlain(Rune rune) => Rune.GetUnicodeCategory(rune) is not
        (UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
        && rune.Value is not (0x061C or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069));
}
