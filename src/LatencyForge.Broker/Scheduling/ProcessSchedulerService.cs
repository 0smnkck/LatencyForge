using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using LatencyForge.Broker.Safety;
using LatencyForge.Broker.Topology;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace LatencyForge.Broker.Scheduling;

public sealed partial class ProcessSchedulerService : IProcessSchedulerService
{
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetLimitedInformation = 0x2000;
    private const int ProcessPowerThrottlingInfoClass = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Audio and capture processes that must NEVER receive automatic EcoQoS throttling.
    /// </summary>
    private static readonly string[] EcoQoSExcludedPrefixes =
    [
        "audiodg", "obs64", "obs32", "voicemeeter", "streamlabs",
        "nvidia broadcast", "wavelink", "elgato", "equalizerapo", "sonar", "steelseriesgg"
    ];

    private readonly IAntiCheatGuard _antiCheatGuard;
    private readonly Win32TopologyService _topologyService;
    private readonly string _rulesFilePath;
    private readonly SemaphoreSlim _rulesLock = new(1, 1);
    private List<ProcessRule> _rulesCache = [];
    private bool _rulesLoaded;

    public ProcessSchedulerService(
        IAntiCheatGuard antiCheatGuard,
        Win32TopologyService topologyService,
        string? rulesFilePath = null)
    {
        _antiCheatGuard = antiCheatGuard;
        _topologyService = topologyService;
        _rulesFilePath = string.IsNullOrWhiteSpace(rulesFilePath)
            ? IpcConstants.DefaultRulesFilePath
            : rulesFilePath;
    }

    public Task<IReadOnlyList<ProcessInfoDto>> EnumerateProcessesAsync(CancellationToken ct = default)
    {
        var list = new List<ProcessInfoDto>();
        foreach (Process proc in Process.GetProcesses())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                uint pid = (uint)proc.Id;
                string name = proc.ProcessName;
                (AntiCheatAssessment assessment, string? exePath) = AssessProcessWithoutOpeningProtected(pid, name);
                bool isSystem = pid <= 4 || proc.SessionId == 0;
                double wsMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);

                ProcessScheduleMode? currentMode = null;
                IReadOnlyList<ushort> assignedCpus = [];
                if (!assessment.IsProtected && pid > 4)
                {
                    (currentMode, assignedCpus) = TryQueryProcessScheduling(pid);
                }

                list.Add(new ProcessInfoDto(
                    ProcessId: pid,
                    ProcessName: name,
                    ExecutablePath: exePath,
                    SessionId: proc.SessionId,
                    IsElevated: false,
                    IsSystemProcess: isSystem,
                    CurrentScheduleMode: currentMode,
                    AssignedCpuIndices: assignedCpus,
                    EcoQoSEnabled: false,
                    WorkingSetMb: wsMb,
                    CpuPercent: 0,
                    AntiCheat: assessment));
            }
            catch
            {
                // Ignore exited or inaccessible transient processes.
            }
            finally
            {
                proc.Dispose();
            }
        }

        list.Sort((a, b) => string.Compare(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<ProcessInfoDto>>(list);
    }

    public Task ApplyToProcessAsync(
        uint processId,
        ProcessScheduleMode mode,
        IReadOnlyList<ushort> targetCpuIndices,
        bool enableEcoQoS,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string procName = TryGetProcessName(processId);
        (AntiCheatAssessment assessment, _) = AssessProcessWithoutOpeningProtected(processId, procName);
        if (!_antiCheatGuard.IsModeAllowed(assessment, mode))
        {
            throw new UnauthorizedAccessException(
                $"Süreç '{procName}' (PID {processId}) için '{mode}' engellendi: {assessment.BlockedReason ?? "Anti-Cheat/PPL koruması"}");
        }

        if (enableEcoQoS && IsEcoQoSExcluded(procName))
        {
            throw new InvalidOperationException(
                $"Ses/yakalama süreci '{procName}' otomatik EcoQoS dışlama listesindedir; ses/kayıt kesintisini önlemek için EcoQoS uygulanmadı.");
        }

        switch (mode)
        {
            case ProcessScheduleMode.CpuSets:
                ApplyCpuSets(processId, targetCpuIndices);
                if (enableEcoQoS)
                {
                    ApplyEcoQoS(processId, enable: true);
                }
                break;

            case ProcessScheduleMode.EcoQoS:
                ApplyEcoQoS(processId, enable: true);
                if (targetCpuIndices.Count > 0)
                {
                    ApplyCpuSets(processId, targetCpuIndices);
                }
                break;

            case ProcessScheduleMode.HardAffinity:
                ApplyHardAffinity(processId, targetCpuIndices);
                if (enableEcoQoS)
                {
                    ApplyEcoQoS(processId, enable: true);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported ProcessScheduleMode.");
        }

        return Task.CompletedTask;
    }

    public Task ClearProcessAssignmentAsync(uint processId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string procName = TryGetProcessName(processId);
        (AntiCheatAssessment assessment, _) = AssessProcessWithoutOpeningProtected(processId, procName);
        if (assessment.IsProtected)
        {
            throw new UnauthorizedAccessException(
                $"Korumalı süreç '{procName}' (PID {processId}) üzerinde işlem yapılamaz.");
        }

        // Empty CPU set resets to system default inheritance.
        using SafeProcessHandle setLimited = OpenProcess(ProcessSetLimitedInformation, false, processId);
        if (!setLimited.IsInvalid)
        {
            SetProcessDefaultCpuSets(setLimited, null, 0);
        }

        ApplyEcoQoS(processId, enable: false);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<ProcessRule>> GetRulesAsync(CancellationToken ct = default)
    {
        await _rulesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRulesLoadedUnlockedAsync(ct).ConfigureAwait(false);
            return _rulesCache.ToList();
        }
        finally
        {
            _rulesLock.Release();
        }
    }

    public async Task UpsertRuleAsync(ProcessRule rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        // Reject creating rules targeting hard-blocked anti-cheat / system names
        string normalized = AntiCheatGuard.NormalizeProcessName(rule.ProcessNamePattern.TrimEnd('*'));
        if (AntiCheatGuard.IsHardBlockedName(normalized, out string matched))
        {
            throw new UnauthorizedAccessException(
                $"Sert koruma listesindeki '{matched}' için zamanlama kuralı eklenemez.");
        }

        await _rulesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRulesLoadedUnlockedAsync(ct).ConfigureAwait(false);
            int idx = _rulesCache.FindIndex(r => string.Equals(r.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _rulesCache[idx] = rule;
            }
            else
            {
                _rulesCache.Add(rule);
            }

            await SaveRulesUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _rulesLock.Release();
        }
    }

    public async Task DeleteRuleAsync(string ruleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        await _rulesLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureRulesLoadedUnlockedAsync(ct).ConfigureAwait(false);
            _rulesCache.RemoveAll(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
            await SaveRulesUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _rulesLock.Release();
        }
    }

    /// <summary>
    /// Zero-polling ETW ProcessStart hook: matches newly started processes against saved rules
    /// and applies CPU Sets / EcoQoS / Affinity if permitted by AntiCheatGuard.
    /// </summary>
    public async Task<bool> OnProcessStartedAsync(uint pid, string exeName, CancellationToken ct = default)
    {
        if (pid <= 4 || string.IsNullOrWhiteSpace(exeName))
        {
            return false;
        }

        IReadOnlyList<ProcessRule> rules = await GetRulesAsync(ct).ConfigureAwait(false);
        string normalized = AntiCheatGuard.NormalizeProcessName(exeName);

        foreach (ProcessRule rule in rules)
        {
            if (!rule.Enabled)
            {
                continue;
            }

            if (!MatchesPattern(normalized, rule.ProcessNamePattern))
            {
                continue;
            }

            AntiCheatAssessment assessment = _antiCheatGuard.AssessProcess(pid, exeName);
            if (!_antiCheatGuard.IsModeAllowed(assessment, rule.ScheduleMode))
            {
                return false;
            }

            bool applyEco = rule.EnableEcoQoS && !IsEcoQoSExcluded(normalized);
            try
            {
                await ApplyToProcessAsync(pid, rule.ScheduleMode, rule.TargetCpuIndices, applyEco, ct).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static bool IsEcoQoSExcluded(string processName)
    {
        string normalized = AntiCheatGuard.NormalizeProcessName(processName);
        foreach (string prefix in EcoQoSExcludedPrefixes)
        {
            if (normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyCpuSets(uint processId, IReadOnlyList<ushort> targetCpuIndices)
    {
        uint[] cpuSetIds = _topologyService.ResolveCpuSetIds(targetCpuIndices);
        using SafeProcessHandle handle = OpenProcess(ProcessSetLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException($"OpenProcess(PROCESS_SET_LIMITED_INFORMATION) failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
        }

        bool ok = SetProcessDefaultCpuSets(handle, cpuSetIds.Length > 0 ? cpuSetIds : null, (uint)cpuSetIds.Length);
        if (!ok)
        {
            throw new InvalidOperationException($"SetProcessDefaultCpuSets failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
        }
    }

    private static void ApplyEcoQoS(uint processId, bool enable)
    {
        // Documented Win32 contract requires PROCESS_SET_INFORMATION (0x0200);
        // fallback to PROCESS_SET_LIMITED_INFORMATION (0x2000) if 0x0200 is denied.
        SafeProcessHandle handle = OpenProcess(ProcessSetInformation, false, processId);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = OpenProcess(ProcessSetLimitedInformation, false, processId);
        }

        using (handle)
        {
            if (handle.IsInvalid)
            {
                throw new InvalidOperationException($"OpenProcess for EcoQoS failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
            }

            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = enable ? ProcessPowerThrottlingExecutionSpeed : 0u
            };

            bool ok = SetProcessInformation(
                handle,
                ProcessPowerThrottlingInfoClass,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());

            if (!ok)
            {
                throw new InvalidOperationException($"SetProcessInformation(ProcessPowerThrottling) failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
            }
        }
    }

    private static void ApplyHardAffinity(uint processId, IReadOnlyList<ushort> targetCpuIndices)
    {
        if (targetCpuIndices.Count == 0)
        {
            throw new ArgumentException("HardAffinity requires at least one target CPU index.", nameof(targetCpuIndices));
        }

        ulong mask = 0;
        foreach (ushort cpu in targetCpuIndices)
        {
            if (cpu >= 64)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(targetCpuIndices),
                    $"HardAffinity mask does not support logical CPU index >= 64 (got {cpu}). Use CPU Sets instead.");
            }
            mask |= 1UL << cpu;
        }

        using SafeProcessHandle handle = OpenProcess(ProcessSetInformation, false, processId);
        if (handle.IsInvalid)
        {
            throw new InvalidOperationException($"OpenProcess(PROCESS_SET_INFORMATION) failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
        }

        if (!SetProcessAffinityMask(handle, (nuint)mask))
        {
            throw new InvalidOperationException($"SetProcessAffinityMask failed for PID {processId}: Win32={Marshal.GetLastWin32Error()}");
        }
    }

    private async Task EnsureRulesLoadedUnlockedAsync(CancellationToken ct)
    {
        if (_rulesLoaded)
        {
            return;
        }

        _rulesLoaded = true;
        if (!File.Exists(_rulesFilePath))
        {
            _rulesCache = [];
            return;
        }

        try
        {
            string json = await File.ReadAllTextAsync(_rulesFilePath, ct).ConfigureAwait(false);
            _rulesCache = JsonSerializer.Deserialize<List<ProcessRule>>(json, JsonOptions) ?? [];
        }
        catch
        {
            _rulesCache = [];
        }
    }

    private async Task SaveRulesUnlockedAsync(CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(_rulesFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = _rulesFilePath + ".tmp";
        string json = JsonSerializer.Serialize(_rulesCache, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, _rulesFilePath, overwrite: true);
    }

    private static bool MatchesPattern(string normalizedName, string pattern)
    {
        string normPattern = AntiCheatGuard.NormalizeProcessName(pattern);
        if (normPattern.EndsWith('*'))
        {
            string prefix = normPattern[..^1];
            return normalizedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return normalizedName.Equals(normPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string TryGetProcessName(uint pid)
    {
        try
        {
            using Process p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch
        {
            return $"pid_{pid}";
        }
    }

    /// <summary>
    /// Shared assessment gate: checks PID<=4 and hard-blocked anti-cheat/system names BEFORE
    /// calling OpenProcess for image path resolution so zero handles are ever opened to protected targets.
    /// </summary>
    private (AntiCheatAssessment Assessment, string? ExecutablePath) AssessProcessWithoutOpeningProtected(uint pid, string procName)
    {
        string normalized = AntiCheatGuard.NormalizeProcessName(procName);
        if (pid <= 4 || AntiCheatGuard.IsHardBlockedName(normalized, out _))
        {
            return (_antiCheatGuard.AssessProcess(pid, procName, executablePath: null), null);
        }

        string? exePath = TryGetProcessImagePath(pid);
        return (_antiCheatGuard.AssessProcess(pid, procName, exePath), exePath);
    }

    private (ProcessScheduleMode? Mode, IReadOnlyList<ushort> CpuIndices) TryQueryProcessScheduling(uint pid)
    {
        try
        {
            using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle.IsInvalid)
            {
                return (null, []);
            }

            // 1. Check soft CPU Sets first (preferred on Windows 11)
            uint[] cpuSetIds = new uint[64];
            if (GetProcessDefaultCpuSets(handle, cpuSetIds, (uint)cpuSetIds.Length, out uint required) && required > 0)
            {
                int count = (int)Math.Min(required, (uint)cpuSetIds.Length);
                ushort[] indices = _topologyService.ResolveLogicalCpuIndices(cpuSetIds.AsSpan(0, count));
                if (indices.Length > 0)
                {
                    return (ProcessScheduleMode.CpuSets, indices);
                }
            }

            // 2. Check hard process affinity mask
            if (GetProcessAffinityMask(handle, out nuint processMask, out nuint systemMask) &&
                processMask != 0 &&
                processMask != systemMask)
            {
                var cpus = new List<ushort>();
                ulong mask = (ulong)processMask;
                for (ushort i = 0; i < 64; i++)
                {
                    if ((mask & (1UL << i)) != 0)
                    {
                        cpus.Add(i);
                    }
                }

                if (cpus.Count > 0)
                {
                    return (ProcessScheduleMode.HardAffinity, cpus);
                }
            }
        }
        catch
        {
            // Leave unrestricted/unknown on access failure.
        }

        return (null, []);
    }

    private static string? TryGetProcessImagePath(uint pid)
    {
        using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle.IsInvalid)
        {
            return null;
        }

        char[] buffer = new char[1024];
        uint size = (uint)buffer.Length;
        unsafe
        {
            fixed (char* ptr = buffer)
            {
                if (QueryFullProcessImageNameW(handle, 0, ptr, ref size))
                {
                    return new string(ptr, 0, (int)size);
                }
            }
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessDefaultCpuSets(
        SafeProcessHandle process,
        uint[]? cpuSetIds,
        uint cpuSetIdCount);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        SafeProcessHandle process,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessDefaultCpuSets(
        SafeProcessHandle process,
        [Out] uint[]? cpuSetIds,
        uint cpuSetIdCount,
        out uint requiredIdCount);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessAffinityMask(
        SafeProcessHandle process,
        out nuint processAffinityMask,
        out nuint systemAffinityMask);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessAffinityMask(
        SafeProcessHandle process,
        nuint processAffinityMask);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        SafeProcessHandle process,
        uint flags,
        char* exeName,
        ref uint size);
}
