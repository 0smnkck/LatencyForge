using System.Runtime.InteropServices;

namespace LatencyForge.Core.Security;

/// <summary>
/// Applies explicit low-privilege cross-integrity labels and DACLs on kernel IPC objects
/// so an unelevated (Medium IL) UI process owned by the same user can talk to elevated
/// (High IL) Collector/Broker Named Pipes and read Shared Memory snapshots.
/// </summary>
public static partial class CrossIntegritySecurity
{
    private const uint SddlRevision1 = 1;
    private const uint SeKernelObject = 6; // SE_KERNEL_OBJECT
    private const uint DaclSecurityInformation = 0x0000_0004;
    private const uint LabelSecurityInformation = 0x0000_0010;

    /// <summary>
    /// Applies a Medium Mandatory Integrity Label (<c>S:(ML;;NW;;;ME)</c>) to a Named Pipe
    /// or other kernel object handle so a Medium IL process can connect when permitted by the DACL.
    /// </summary>
    public static bool TrySetMediumIntegrityLabel(SafeHandle kernelHandle, out int win32Error)
    {
        return TryApplySddl(
            kernelHandle,
            "S:(ML;;NW;;;ME)",
            applyDacl: false,
            applyLabel: true,
            out win32Error);
    }

    /// <summary>
    /// Applies a read-only user DACL plus Medium Mandatory Integrity Label to a Shared Memory
    /// section handle (<c>D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;{userSid})S:(ML;;NW;;;ME)</c>).
    /// </summary>
    public static bool TrySetSharedMemoryReadDaclAndMediumLabel(
        SafeHandle shmHandle,
        string userSid,
        out int win32Error)
    {
        if (string.IsNullOrWhiteSpace(userSid))
        {
            win32Error = 87; // ERROR_INVALID_PARAMETER
            return false;
        }

        string sddl = $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;{userSid})S:(ML;;NW;;;ME)";
        return TryApplySddl(
            shmHandle,
            sddl,
            applyDacl: true,
            applyLabel: true,
            out win32Error);
    }

    private static bool TryApplySddl(
        SafeHandle kernelHandle,
        string sddl,
        bool applyDacl,
        bool applyLabel,
        out int win32Error)
    {
        win32Error = 0;
        if (kernelHandle.IsInvalid || kernelHandle.IsClosed)
        {
            win32Error = 6; // ERROR_INVALID_HANDLE
            return false;
        }

        IntPtr securityDescriptor = IntPtr.Zero;
        bool refAdded = false;
        try
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl,
                    SddlRevision1,
                    out securityDescriptor,
                    out _))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            uint securityInfo = 0;
            IntPtr pDacl = IntPtr.Zero;
            IntPtr pSacl = IntPtr.Zero;

            if (applyDacl)
            {
                if (!GetSecurityDescriptorDacl(securityDescriptor, out _, out pDacl, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                securityInfo |= DaclSecurityInformation;
            }

            if (applyLabel)
            {
                if (!GetSecurityDescriptorSacl(securityDescriptor, out _, out pSacl, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                securityInfo |= LabelSecurityInformation;
            }

            kernelHandle.DangerousAddRef(ref refAdded);
            uint result = SetSecurityInfo(
                kernelHandle.DangerousGetHandle(),
                SeKernelObject,
                securityInfo,
                IntPtr.Zero,
                IntPtr.Zero,
                pDacl,
                pSacl);

            if (result != 0)
            {
                win32Error = unchecked((int)result);
                return false;
            }

            return true;
        }
        finally
        {
            if (refAdded)
            {
                kernelHandle.DangerousRelease();
            }

            if (securityDescriptor != IntPtr.Zero)
            {
                LocalFree(securityDescriptor);
            }
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSdRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out IntPtr pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSecurityDescriptorSacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclPresent,
        out IntPtr pSacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbSaclDefaulted);

    [LibraryImport("advapi32.dll")]
    private static partial uint SetSecurityInfo(
        IntPtr handle,
        uint objectType,
        uint securityInfo,
        IntPtr psidOwner,
        IntPtr psidGroup,
        IntPtr pDacl,
        IntPtr pSacl);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr hMem);
}
