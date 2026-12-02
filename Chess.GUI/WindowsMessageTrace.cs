using System.Runtime.InteropServices;
using Chess.Lib.UI;
using SDL3;

namespace Chess.GUI;

/// <summary>
/// CHESS_UI_LOG=1 on Windows: the mouse-button and pointer messages SDL takes off this thread's queue, logged before
/// SDL turns them into events (<c>SDL_SetWindowsMessageHook</c>). A click that reaches the game late or not at all then
/// shows which of three it was. Windows posted it late: its message time is already late. It waited in this thread's
/// queue: it is taken long after its message time. SDL had it on time and made nothing of it, or made it late: a "win"
/// line on time with no "input queued" line after it, or one long after it.
///
/// <para>Each line also says whether SDL will ignore the message: SDL drops a mouse button or move whose lParam equals
/// the last mouse WM_POINTERUPDATE's, taking it for a duplicate of a pointer message. The one is in client coordinates
/// and the other in screen coordinates, so they agree only when the client area starts at the screen's corner.</para>
/// </summary>
internal static class WindowsMessageTrace
{
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205;
    private const uint WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2;
    private const uint WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247;
    private const int PT_MOUSE = 4;

    // MSG on a 64-bit process: hwnd 0, message 8, wParam 16, lParam 24, time 32, pt 36.
    private const int OffMessage = 8, OffWParam = 16, OffLParam = 24, OffTime = 32, OffPtX = 36, OffPtY = 40;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern bool GetPointerType(uint pointerId, out int pointerType);
    [DllImport("user32.dll")] private static extern nint GetMessageExtraInfo();
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();

    // SDL keeps the function pointer for the life of the process, so the delegate behind it must live as long.
    private static SDL.WindowsMessageHook? s_hook;

    private static nint s_lastMousePointerUpdate = -1;
    // The last WM_MOUSEMOVE SDL was given: SDL places a button event where its last motion left the pointer, not where
    // the button message says, so a press with no move before it at its own position lands where the pointer was.
    private static nint s_lastMoveLParam = -1;
    private static long s_lastMoveAt;
    private static bool s_moveSinceButton;
    private static int s_pointerUpdatesSinceLogged;
    private static long s_lastPointerUpdateLogged;
    private static long s_lateLoggedSecond;
    private static int s_lateLoggedThisSecond;

    public static void Install()
    {
        if (!UiTrace.Enabled || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
        s_hook = OnMessage;
        SDL.SetWindowsMessageHook(s_hook, IntPtr.Zero);
        UiTrace.Write("win: tracing mouse button and pointer messages as SDL takes them");
    }

    private static bool OnMessage(IntPtr userdata, IntPtr msg)
    {
        try
        {
            Trace(msg);
        }
        catch
        {
            // A trace must never stop a message.
        }
        return true;
    }

    private static void Trace(IntPtr msg)
    {
        var message = (uint)Marshal.ReadInt32(msg, OffMessage);
        var time = (uint)Marshal.ReadInt32(msg, OffTime);
        // Both on the system tick, so the age is good to about 16 ms.
        var age = (int)(GetTickCount() - time);

        switch (message)
        {
            case WM_LBUTTONDOWN or WM_LBUTTONUP or WM_LBUTTONDBLCLK or WM_RBUTTONDOWN or WM_RBUTTONUP
                or WM_NCLBUTTONDOWN or WM_NCLBUTTONUP:
            {
                var hwnd = Marshal.ReadIntPtr(msg, 0);
                var lParam = Marshal.ReadIntPtr(msg, OffLParam);
                var origin = new Point();
                ClientToScreen(hwnd, ref origin);
                // SDL's GetMouseMessageSource: the extra info of a message a pen or a finger made carries this signature.
                var extra = (long)GetMessageExtraInfo();
                var source = (extra & 0xFFFFFF00) == 0xFF515700 ? ((extra & 0x80) != 0 ? ", made by touch" : ", made by a pen") : "";
                var ignored = lParam == s_lastMousePointerUpdate ? ", SDL WILL IGNORE IT (same lParam as the last mouse pointer update)" : "";
                var lastMove = !s_moveSinceButton
                    ? "; no WM_MOUSEMOVE since the last button message"
                    : $"; last WM_MOUSEMOVE at {LowWord(s_lastMoveLParam)},{HighWord(s_lastMoveLParam)}, "
                        + $"{(System.Diagnostics.Stopwatch.GetTimestamp() - s_lastMoveAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms before"
                        + (s_lastMoveLParam == lParam ? "" : ", NOT WHERE THIS ONE IS");
                s_moveSinceButton = false;
                UiTrace.Write($"win {Name(message)} at {LowWord(lParam)},{HighWord(lParam)} (screen {Marshal.ReadInt32(msg, OffPtX)},"
                    + $"{Marshal.ReadInt32(msg, OffPtY)}, client origin {origin.X},{origin.Y}), taken {age} ms after its message time"
                    + source + ignored + lastMove);
                break;
            }

            case WM_MOUSEMOVE:
                s_lastMoveLParam = Marshal.ReadIntPtr(msg, OffLParam);
                s_lastMoveAt = System.Diagnostics.Stopwatch.GetTimestamp();
                s_moveSinceButton = true;
                if (age > 50) UiTrace.Write($"win WM_MOUSEMOVE taken {age} ms after its message time");
                break;

            case WM_POINTERUPDATE or WM_POINTERDOWN or WM_POINTERUP:
            {
                var pointerId = (uint)(Marshal.ReadIntPtr(msg, OffWParam) & 0xFFFF);
                if (!GetPointerType(pointerId, out var type)) type = -1;
                if (message == WM_POINTERUPDATE && type == PT_MOUSE)
                {
                    s_lastMousePointerUpdate = Marshal.ReadIntPtr(msg, OffLParam);
                    // These come with every move once they come at all: say that they do, not each one.
                    s_pointerUpdatesSinceLogged++;
                    var now = Environment.TickCount64;
                    if (now - s_lastPointerUpdateLogged < 1000) break;
                    s_lastPointerUpdateLogged = now;
                    UiTrace.Write($"win WM_POINTERUPDATE from the mouse ({s_pointerUpdatesSinceLogged} since the last such line)");
                    s_pointerUpdatesSinceLogged = 0;
                    break;
                }
                UiTrace.Write($"win {Name(message)} pointer type {type}, taken {age} ms after its message time");
                break;
            }

            default:
                // Anything else that waited: a queue that was not being emptied shows here whatever the message.
                if (age > 50)
                {
                    var second = Environment.TickCount64 / 1000;
                    if (second != s_lateLoggedSecond) { s_lateLoggedSecond = second; s_lateLoggedThisSecond = 0; }
                    if (++s_lateLoggedThisSecond <= 10)
                        UiTrace.Write($"win message 0x{message:X4} taken {age} ms after its message time");
                }
                break;
        }
    }

    private static string Name(uint message) => message switch
    {
        WM_LBUTTONDOWN => "WM_LBUTTONDOWN",
        WM_LBUTTONUP => "WM_LBUTTONUP",
        WM_LBUTTONDBLCLK => "WM_LBUTTONDBLCLK",
        WM_RBUTTONDOWN => "WM_RBUTTONDOWN",
        WM_RBUTTONUP => "WM_RBUTTONUP",
        WM_NCLBUTTONDOWN => "WM_NCLBUTTONDOWN",
        WM_NCLBUTTONUP => "WM_NCLBUTTONUP",
        WM_POINTERDOWN => "WM_POINTERDOWN",
        WM_POINTERUP => "WM_POINTERUP",
        WM_POINTERUPDATE => "WM_POINTERUPDATE",
        _ => $"0x{message:X4}"
    };

    private static int LowWord(nint value) => (short)(value & 0xFFFF);
    private static int HighWord(nint value) => (short)((value >> 16) & 0xFFFF);
}
