using System.Collections.Immutable;
using System.Diagnostics;
using DIR.Lib;

namespace Chess.Lib.UI;

/// <summary>
/// A debug trace of the pixel UI: input as each thread sees it, what each change asks to repaint, and what each frame
/// repaints. Off (null) unless a host sets <see cref="Sink"/>; Chess.GUI does when started with CHESS_UI_LOG=1,
/// writing to stderr. Every line carries the milliseconds since the trace was loaded and the managed thread, because
/// the bugs it exists for are races between the render thread and the game thread.
/// </summary>
public static class UiTrace
{
    private static readonly long Start = Stopwatch.GetTimestamp();

    /// <summary>
    /// The <see cref="Stopwatch"/> reading every line's milliseconds count from. The clock is the machine's, not the
    /// process's, so another process can place its own readings on the trace's timeline (the real-click soak test does).
    /// </summary>
    public static long StartTimestamp => Start;

    /// <summary>Where lines go. Null, the default, traces nothing.</summary>
    public static System.Action<string>? Sink { get; set; }

    /// <summary>Whether anything is traced: test it before building a line, so an untraced run formats nothing.</summary>
    public static bool Enabled => Sink is not null;

    public static void Write(string message)
    {
        if (Sink is not { } sink) return;
        var ms = Stopwatch.GetElapsedTime(Start).TotalMilliseconds;
        sink($"[ui {ms,9:F1} T{Environment.CurrentManagedThreadId,-2}] {message}");
    }

    public static string Describe(RectInt r)
    {
        var n = r.Normalized();
        return $"{n.UpperLeft.X},{n.UpperLeft.Y} {n.Width}x{n.Height}";
    }

    public static string Describe(RectInt? r) => r is { } rect ? Describe(rect) : "none";

    public static string Describe(RectF32 r) => $"{r.X:F0},{r.Y:F0} {r.Width:F0}x{r.Height:F0}";

    public static string Describe(ImmutableArray<RectInt> rects)
        => rects.IsDefaultOrEmpty ? "[]" : $"[{string.Join("; ", rects.Select(Describe))}]";

    /// <summary>Whether <paramref name="outer"/> covers all of <paramref name="inner"/>.</summary>
    public static bool Covers(RectF32 outer, RectInt inner)
    {
        var n = inner.Normalized();
        return outer.X <= n.UpperLeft.X && outer.Y <= n.UpperLeft.Y
            && outer.X + outer.Width >= n.LowerRight.X && outer.Y + outer.Height >= n.LowerRight.Y;
    }
}
