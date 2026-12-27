using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LatencyForge.Core.Security;

/// <summary>
/// Authenticates local Named Pipe clients by inspecting the connecting process ID and canonical executable path.
/// </summary>
public static partial class PipeClientAuthenticator
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int MaxImagePathChars = 32_768;
    private const string UiExecutableName = "LatencyForge.UI.exe";
    private const string UiProjectName = "LatencyForge.UI";

    private static readonly string[] RelativeBuildLayouts =
    [
        Path.Combine("bin", "Release", "net10.0-windows", UiExecutableName),
        Path.Combine("bin", "x64", "Release", "net10.0-windows", UiExecutableName),
        Path.Combine("bin", "Debug", "net10.0-windows", UiExecutableName),
        Path.Combine("bin", "x64", "Debug", "net10.0-windows", UiExecutableName)
    ];

    public static bool TryGetClientProcessIdentity(
        SafePipeHandle pipeHandle,
        out uint clientPid,
        out string? fullImagePath)
    {
        clientPid = 0;
        fullImagePath = null;

        if (pipeHandle.IsInvalid || pipeHandle.IsClosed)
        {
            return false;
        }

        if (!GetNamedPipeClientProcessId(pipeHandle, out clientPid) || clientPid == 0)
        {
            clientPid = 0;
            return false;
        }

        IntPtr processHandle = OpenProcess(ProcessQueryLimitedInformation, bInheritHandle: false, clientPid);
        if (processHandle == IntPtr.Zero)
        {
            clientPid = 0;
            return false;
        }

        char[] buffer = ArrayPool<char>.Shared.Rent(MaxImagePathChars);
        try
        {
            uint size = (uint)buffer.Length;
            bool ok = QueryProcessImagePath(processHandle, buffer, ref size);
            if (!ok || size == 0)
            {
                clientPid = 0;
                return false;
            }

            fullImagePath = new string(buffer, 0, (int)size);
            return !string.IsNullOrWhiteSpace(fullImagePath);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
            _ = CloseHandle(processHandle);
        }
    }

    public static bool IsAllowedUiClientPath(string? clientImagePath, string serverBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(clientImagePath) || string.IsNullOrWhiteSpace(serverBaseDirectory))
        {
            return false;
        }

        if (clientImagePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            clientImagePath.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        string clientFull;
        string serverBaseFull;
        try
        {
            clientFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientImagePath));
            serverBaseFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverBaseDirectory));
        }
        catch
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(clientFull), UiExecutableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Co-located deployment (all executables in the same directory)
        string colocated = Path.GetFullPath(Path.Combine(serverBaseFull, UiExecutableName));
        if (string.Equals(clientFull, colocated, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Solution/dev sibling layout matching PipeTransport.LocateSiblingExecutable
        var dir = new DirectoryInfo(serverBaseFull);
        for (int i = 0; i < 6 && dir is not null; i++)
        {
            foreach (string layout in RelativeBuildLayouts)
            {
                string directCandidate = Path.GetFullPath(Path.Combine(dir.FullName, UiProjectName, layout));
                if (string.Equals(clientFull, directCandidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string srcCandidate = Path.GetFullPath(Path.Combine(dir.FullName, "src", UiProjectName, layout));
                if (string.Equals(clientFull, srcCandidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            dir = dir.Parent;
        }

        return false;
    }

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool QueryProcessImagePath(IntPtr processHandle, char[] buffer, ref uint size)
    {
        fixed (char* ptr = buffer)
        {
            return QueryFullProcessImageNameW(processHandle, 0, ptr, ref size);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);
}
