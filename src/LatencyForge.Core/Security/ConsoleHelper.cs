using System.Runtime.InteropServices;

namespace LatencyForge.Core.Security;

/// <summary>
/// Allows WinExe (no-console-window) helper executables to remain completely windowless when
/// launched elevated in headless mode, while still attaching to an interactive parent terminal
/// for CLI diagnostics (<c>--self-test</c>, <c>--dump-*</c>, <c>--help</c>).
/// </summary>
public static partial class ConsoleHelper
{
    private const uint AttachParentProcess = 0xFFFF_FFFF;

    /// <summary>
    /// Attaches to the parent console only when NOT running in headless mode and stdout is NOT redirected.
    /// </summary>
    public static void AttachParentConsoleIfInteractiveCli(bool isHeadless)
    {
        if (isHeadless)
        {
            return;
        }

        try
        {
            if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
            {
                _ = AttachConsole(AttachParentProcess);
            }
        }
        catch
        {
            // Best-effort for interactive terminals only.
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint dwProcessId);
}
