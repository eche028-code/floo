using System.Runtime.InteropServices;

namespace Floo.Core;

/// <summary>
/// Helps a console program behave when it was opened by a double-click or from the Start
/// Menu. In that case Windows gives it a console window of its own, which closes the moment
/// the program ends, before anyone can read what it said.
/// </summary>
public static partial class ConsoleWindow
{
    /// <summary>True when this program is alone in its console window and a person is looking at it.</summary>
    public static bool IsOwn
    {
        get
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
            {
                return false;
            }

            unsafe
            {
                // Counts the processes attached to this console. Started from a shell, the shell is one of them.
                var ids = stackalloc uint[4];
                return GetConsoleProcessList(ids, 4) == 1;
            }
        }
    }

    /// <summary>Waits for Enter before the window closes, when the window would otherwise vanish.</summary>
    public static void PauseIfOwn()
    {
        if (!IsOwn)
        {
            return;
        }

        Console.WriteLine();
        Console.Write("Press Enter to close this window.");
        Console.ReadLine();
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial uint GetConsoleProcessList(uint* processIds, uint count);
}
