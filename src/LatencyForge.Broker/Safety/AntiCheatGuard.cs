using System.Diagnostics;
using System.Runtime.InteropServices;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace LatencyForge.Broker.Safety;

public sealed partial class AntiCheatGuard : IAntiCheatGuard
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessProtectionInformationClass = 61;

    private static readonly string[] HardBlockedExactNames =
    [
        "vgk", "vgc", "league of legends", "beservice", "system", "idle",
        "csrss", "lsass", "smss", "wininit", "services", "dwm", "audiodg", "winlogon",
        "registry", "memory compression", "secure system", "fontdrvhost", "sihost"
    ];

    private static readonly string[] HardBlockedPrefixes =
    [
        "valorant", "easyanticheat", "eac", "battleye", "faceit", "ricochet", "vanguard"
    ];

    private static readonly (string Pattern, string DisplayName)[] ActiveAntiCheatSignatures =
    [
        ("vgc", "Riot Vanguard"),
        ("vgk", "Riot Vanguard"),
        ("vgtray", "Riot Vanguard"),
        ("valorant", "Riot Vanguard (Valorant)"),
        ("easyanticheat", "Easy Anti-Cheat"),
        ("eac", "Easy Anti-Cheat"),
        ("beservice", "BattlEye"),
        ("battleye", "BattlEye"),
        ("faceit", "FACEIT Anti-Cheat"),
        ("ricochet", "RICOCHET Anti-Cheat"),
        ("randgrid", "RICOCHET Anti-Cheat")
    ];

    public AntiCheatAssessment AssessProcess(uint processId, string processName, string? executablePath = null)
    {
        string normalized = NormalizeProcessName(processName);
        var detected = new List<string>();

        if (processId <= 4)
        {
            return new AntiCheatAssessment(
                IsProtected: true,
                DetectedAntiCheats: ["Windows Kernel / System"],
                AllowedModes: [],
                BlockedReason: "Sistem/çekirdek süreçlerine (PID <= 4) müdahale yasaktır.",
                RiskLevel: "Critical");
        }

        if (IsHardBlockedName(normalized, out string matchedRule))
        {
            detected.Add(matchedRule);
            return new AntiCheatAssessment(
                IsProtected: true,
                DetectedAntiCheats: detected,
                AllowedModes: [],
                BlockedReason: $"Sert koruma listesi eşleşmesi ('{matchedRule}'). Bu sürece hiçbir zaman dokunulmaz.",
                RiskLevel: "Critical");
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string lowerPath = executablePath.ToLowerInvariant();
            if (lowerPath.Contains("riot vanguard", StringComparison.Ordinal) ||
                lowerPath.Contains("easyanticheat", StringComparison.Ordinal) ||
                lowerPath.Contains("battleye", StringComparison.Ordinal) ||
                lowerPath.Contains("faceit", StringComparison.Ordinal))
            {
                detected.Add("Anti-Cheat Path Match");
                return new AntiCheatAssessment(
                    IsProtected: true,
                    DetectedAntiCheats: detected,
                    AllowedModes: [],
                    BlockedReason: "Anti-cheat dizininde çalışan süreç korumalıdır.",
                    RiskLevel: "Critical");
            }
        }

        PplQueryResult ppl = QueryProcessProtection(processId);
        if (ppl.IsProtectedOrUnknown)
        {
            detected.Add(ppl.Reason);
            return new AntiCheatAssessment(
                IsProtected: true,
                DetectedAntiCheats: detected,
                AllowedModes: [],
                BlockedReason: $"PPL/PP veya erişim korumalı süreç ({ppl.Reason}). Güvenlik gereği fail-closed engellendi.",
                RiskLevel: "High");
        }

        return new AntiCheatAssessment(
            IsProtected: false,
            DetectedAntiCheats: [],
            AllowedModes: [ProcessScheduleMode.CpuSets, ProcessScheduleMode.EcoQoS, ProcessScheduleMode.HardAffinity],
            BlockedReason: null,
            RiskLevel: "Low");
    }

    public bool IsModeAllowed(AntiCheatAssessment assessment, ProcessScheduleMode requestedMode)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        if (assessment.IsProtected)
        {
            return false;
        }

        return assessment.AllowedModes.Contains(requestedMode);
    }

    /// <summary>
    /// Detects whether any kernel anti-cheat session (Vanguard, EAC, BattlEye, FACEIT, Ricochet) is currently active.
    /// Auto-freezes hardware/IRQ mutations when true.
    /// </summary>
    public bool IsProtectedSessionActive() => GetActiveAntiCheats().Count > 0;

    public IReadOnlyList<string> GetActiveAntiCheats()
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                string name = NormalizeProcessName(proc.ProcessName);
                foreach ((string pattern, string displayName) in ActiveAntiCheatSignatures)
                {
                    if (name.Equals(pattern, StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        active.Add(displayName);
                    }
                }
            }
            catch
            {
                // Ignore transient exited processes.
            }
            finally
            {
                proc.Dispose();
            }
        }

        return [.. active];
    }

    public static bool IsHardBlockedName(string normalizedName, out string matchedRule)
    {
        foreach (string exact in HardBlockedExactNames)
        {
            if (normalizedName.Equals(exact, StringComparison.OrdinalIgnoreCase))
            {
                matchedRule = exact;
                return true;
            }
        }

        foreach (string prefix in HardBlockedPrefixes)
        {
            if (normalizedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                matchedRule = prefix + "*";
                return true;
            }
        }

        matchedRule = string.Empty;
        return false;
    }

    public static string NormalizeProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        string trimmed = Path.GetFileName(processName.Trim());
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.ToLowerInvariant();
    }

    /// <summary>
    /// Queries PS_PROTECTION via NtQueryInformationProcess(ProcessProtectionInformation = 61) using only
    /// PROCESS_QUERY_LIMITED_INFORMATION (0x1000). Never uses PROCESS_ALL_ACCESS or SeDebugPrivilege.
    /// Fails closed (treats access denied / unknown protection as protected).
    /// </summary>
    internal static PplQueryResult QueryProcessProtection(uint processId)
    {
        using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            return new PplQueryResult(true, $"AccessDenied/OpenFailed (Win32={err})");
        }

        int ntStatus = NtQueryInformationProcess(
            handle,
            ProcessProtectionInformationClass,
            out byte protection,
            sizeof(byte),
            out uint returnLength);

        // NT_SUCCESS semantics (status >= 0); never call GetLastWin32Error() for ntdll calls.
        if (ntStatus < 0 || returnLength != sizeof(byte))
        {
            return new PplQueryResult(true, $"NtQueryProtectionFailed (NTSTATUS=0x{ntStatus:X8})");
        }

        int protectionType = protection & 0x07;
        int signer = (protection >> 4) & 0x0F;

        return protectionType switch
        {
            0 => new PplQueryResult(false, "Unprotected"),
            1 => new PplQueryResult(true, $"PPL (Signer={signer})"),
            2 => new PplQueryResult(true, $"PP (Signer={signer})"),
            _ => new PplQueryResult(true, $"UnknownProtection (Type={protectionType}, Signer={signer})")
        };
    }

    internal readonly record struct PplQueryResult(bool IsProtectedOrUnknown, string Reason);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(
        SafeProcessHandle processHandle,
        int processInformationClass,
        out byte processInformation,
        uint processInformationLength,
        out uint returnLength);
}
