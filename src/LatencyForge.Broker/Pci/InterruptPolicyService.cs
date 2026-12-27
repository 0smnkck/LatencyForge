using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using LatencyForge.Broker.Rollback;
using LatencyForge.Broker.Safety;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using Microsoft.Win32;

namespace LatencyForge.Broker.Pci;

public sealed partial class InterruptPolicyService : IInterruptPolicyService
{
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfAllClasses = 0x00000004;
    private const uint DicsFlagGlobal = 0x00000001;
    private const uint DiregDev = 0x00000001;
    private const uint KeyRead = 0x00020019;
    private const uint SpdrpDeviceDesc = 0x00000000;
    private const uint SpdrpService = 0x00000004;
    private const uint SpdrpClass = 0x00000007;
    private const uint SpdrpFriendlyName = 0x0000000C;
    private const uint SpdrpLocationInfo = 0x0000000D;
    private const int ErrorNoMoreItems = 259;

    private const uint IrqPolicyMachineDefault = 0;
    private const uint IrqPolicySpecifiedProcessors = 4;
    private const uint IrqPolicySpreadMessagesAcrossAllProcessors = 5;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// Logical/class driver -> PCI device class & service affinity map with confidence weights.
    /// </summary>
    private static readonly Dictionary<string, (string[] TargetClasses, string[] TargetServices, string Reason)> ClassDriverMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["dxgkrnl.sys"] = (["Display"], ["nvlddmkm", "amdkmdag", "amdwddmg", "igdkmd64", "igdkmdn64", "xe"], "DirectX Graphics Kernel -> GPU Display Controller"),
            ["nvlddmkm.sys"] = (["Display"], ["nvlddmkm"], "NVIDIA Display Miniport -> NVIDIA GPU"),
            ["amdkmdag.sys"] = (["Display"], ["amdkmdag", "amdwddmg"], "AMD Display Miniport -> AMD GPU"),
            ["ndis.sys"] = (["Net"], ["rt640x64", "rtcx21x64", "e1dexpress", "e2fexpress", "igc", "netwtw10", "netwtw14", "mtkwl6ex"], "NDIS Network Stack -> PCIe Network Adapter"),
            ["storport.sys"] = (["SCSIAdapter"], ["stornvme", "storahci", "iaStorAC", "iaStorVD", "secnvme"], "StorPort Storage Stack -> NVMe/SATA/RAID Controller"),
            ["stornvme.sys"] = (["SCSIAdapter"], ["stornvme"], "Microsoft NVMe Driver -> NVMe SSD Controller"),
            ["hdaudbus.sys"] = (["System", "MEDIA"], ["HDAudBus", "IntcAzAudAddService"], "HD Audio Bus -> PCIe HD Audio Controller"),
            ["usbxhci.sys"] = (["USB"], ["USBXHCI"], "USB 3.x Host Controller -> xHCI PCIe Controller"),
            ["wdf01000.sys"] = (["USB", "Net", "HIDClass", "System"], ["USBXHCI", "netwtw10", "netwtw14"], "KMDF Framework -> Shared WDF PCIe Device (Lower Confidence)")
        };

    private readonly TransactionalJournal? _journal;
    private readonly AntiCheatGuard _antiCheatGuard;
    private bool _expertModeConfirmed;

    public InterruptPolicyService(
        TransactionalJournal? journal,
        AntiCheatGuard antiCheatGuard,
        bool expertModeConfirmed = false)
    {
        _journal = journal;
        _antiCheatGuard = antiCheatGuard;
        _expertModeConfirmed = expertModeConfirmed;
    }

    public bool ExpertModeConfirmed
    {
        get => _expertModeConfirmed;
        set => _expertModeConfirmed = value;
    }

    /// <summary>
    /// Pure helper: encodes logical CPU indices (0..63) into an 8-byte little-endian KAFFINITY REG_BINARY buffer.
    /// Rejects empty sets and multi-group (>=64) indices cleanly because KAFFINITY carries no processor group ID.
    /// </summary>
    public static byte[] EncodeAffinityMask(IReadOnlyList<int> cpuIndices)
    {
        ArgumentNullException.ThrowIfNull(cpuIndices);
        if (cpuIndices.Count == 0)
        {
            throw new ArgumentException("At least one CPU index is required for AssignmentSetOverride.", nameof(cpuIndices));
        }

        ulong mask = 0;
        foreach (int cpu in cpuIndices)
        {
            if (cpu < 0 || cpu >= 64)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cpuIndices),
                    $"KAFFINITY AssignmentSetOverride only supports single-group CPU indices 0..63 (got {cpu}).");
            }

            mask |= 1UL << cpu;
        }

        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, mask);
        return bytes;
    }

    public static IReadOnlyList<ushort> DecodeAffinityMask(ulong mask)
    {
        var cpus = new List<ushort>();
        for (ushort i = 0; i < 64; i++)
        {
            if ((mask & (1UL << i)) != 0)
            {
                cpus.Add(i);
            }
        }
        return cpus;
    }

    /// <summary>
    /// Validates whether pinning a PCI device to the requested CPU indices violates multi-queue / shared controller guardrails.
    /// </summary>
    public static (bool Allowed, string? WarningReason) ValidateAutoPinGuardrail(
        PciDeviceIrqInfo device,
        IReadOnlyList<ushort> targetCpuIndices,
        bool allowExpertOverride)
    {
        int distinctCpuCount = targetCpuIndices.Distinct().Count();
        if (distinctCpuCount == 1)
        {
            bool isMultiQueueNvme =
                device.DevicePolicy == IrqPolicySpreadMessagesAcrossAllProcessors ||
                device.DeviceClass.Equals("SCSIAdapter", StringComparison.OrdinalIgnoreCase) ||
                (device.DriverServiceName?.Contains("nvme", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (device.DriverServiceName?.Contains("raid", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (device.DriverServiceName?.Contains("iastor", StringComparison.OrdinalIgnoreCase) ?? false);

            if (isMultiQueueNvme && !allowExpertOverride)
            {
                return (false, "Çok kuyruklu NVMe/RAID denetleyicisini tek çekirdeğe sabitlemek (DevicePolicy=5 -> 4) I/O darboğazına yol açabilir. Yalnızca Uzman Modu ile geçersiz kılınabilir.");
            }

            bool isRssNic = device.DeviceClass.Equals("Net", StringComparison.OrdinalIgnoreCase) && device.MsiMessageLimit > 1;
            if (isRssNic && !allowExpertOverride)
            {
                return (false, "RSS çok kuyruklu ağ bağdaştırıcısını tek çekirdeğe sabitlemek ağ kuyruğu verimini düşürür. Çoklu çekirdek seçin veya Uzman Modunu onaylayın.");
            }

            bool isSharedXhci = device.DeviceClass.Equals("USB", StringComparison.OrdinalIgnoreCase) &&
                (device.DriverServiceName?.Equals("USBXHCI", StringComparison.OrdinalIgnoreCase) ?? false);
            if (isSharedXhci && !allowExpertOverride)
            {
                return (false, "Paylaşımlı USB xHCI denetleyicisi birden fazla cihazı (fare/klavye/ses/disk) yönetiyor olabilir. Uzman Modu onayı gerekir.");
            }
        }

        return (true, null);
    }

    public Task<IReadOnlyList<PciDeviceIrqInfo>> EnumeratePciDevicesAsync(CancellationToken ct = default)
    {
        var devices = new List<PciDeviceIrqInfo>();
        IntPtr devInfoSet = SetupDiGetClassDevsW(IntPtr.Zero, "PCI", IntPtr.Zero, DigcfPresent | DigcfAllClasses);
        if (devInfoSet == IntPtr.Zero || devInfoSet == InvalidHandleValue)
        {
            return Task.FromResult<IReadOnlyList<PciDeviceIrqInfo>>(devices);
        }

        try
        {
            uint index = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var devInfoData = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
                if (!SetupDiEnumDeviceInfo(devInfoSet, index++, ref devInfoData))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ErrorNoMoreItems)
                    {
                        break;
                    }
                    break;
                }

                string? instanceId = GetDeviceInstanceId(devInfoSet, ref devInfoData);
                if (string.IsNullOrWhiteSpace(instanceId))
                {
                    continue;
                }

                string friendlyName = GetDevicePropertyString(devInfoSet, ref devInfoData, SpdrpFriendlyName)
                    ?? GetDevicePropertyString(devInfoSet, ref devInfoData, SpdrpDeviceDesc)
                    ?? instanceId;
                string deviceClass = GetDevicePropertyString(devInfoSet, ref devInfoData, SpdrpClass) ?? "Unknown";
                string? serviceName = GetDevicePropertyString(devInfoSet, ref devInfoData, SpdrpService);
                string? location = GetDevicePropertyString(devInfoSet, ref devInfoData, SpdrpLocationInfo);
                string? driverImage = ResolveServiceImageName(serviceName);

                ReadInterruptManagementViaSetupApi(
                    devInfoSet,
                    ref devInfoData,
                    out bool msiSupported,
                    out bool msiEnabled,
                    out int msiLimit,
                    out uint devicePolicy,
                    out uint devicePriority,
                    out ulong affinityMask);

                bool rebootRequired = IsRebootRequiredClass(deviceClass, serviceName);

                devices.Add(new PciDeviceIrqInfo(
                    InstanceId: instanceId,
                    FriendlyName: friendlyName,
                    DeviceClass: deviceClass,
                    DriverServiceName: serviceName,
                    DriverImageName: driverImage,
                    PciLocation: location,
                    MsiSupported: msiSupported,
                    MsiEnabled: msiEnabled,
                    MsiMessageLimit: msiLimit,
                    MaxMsiSupported: msiSupported ? Math.Max(msiLimit, 1) : 0,
                    DevicePolicy: devicePolicy,
                    DevicePriority: devicePriority,
                    AffinityMask: affinityMask,
                    AssignedCpuIndices: DecodeAffinityMask(affinityMask),
                    RebootRequired: rebootRequired));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        devices.Sort((a, b) => string.Compare(a.DeviceClass, b.DeviceClass, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<PciDeviceIrqInfo>>(devices);
    }

    public async Task<IReadOnlyList<DriverToPciCandidate>> ResolveDriverToPciAsync(string driverImageName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driverImageName);
        string normalized = Path.GetFileName(driverImageName.Trim());
        string stem = normalized.EndsWith(".sys", StringComparison.OrdinalIgnoreCase) ? normalized[..^4] : normalized;

        IReadOnlyList<PciDeviceIrqInfo> devices = await EnumeratePciDevicesAsync(ct).ConfigureAwait(false);
        var candidates = new List<DriverToPciCandidate>();

        foreach (PciDeviceIrqInfo dev in devices)
        {
            double score = 0.0;
            string reason = string.Empty;

            if (!string.IsNullOrWhiteSpace(dev.DriverImageName) &&
                Path.GetFileName(dev.DriverImageName).Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                score = 0.98;
                reason = $"Direct service image match ({dev.DriverServiceName} -> {dev.DriverImageName})";
            }
            else if (!string.IsNullOrWhiteSpace(dev.DriverServiceName) &&
                     dev.DriverServiceName.Equals(stem, StringComparison.OrdinalIgnoreCase))
            {
                score = 0.95;
                reason = $"Direct service name match ({dev.DriverServiceName})";
            }
            else if (ClassDriverMap.TryGetValue(normalized, out var map))
            {
                if (!string.IsNullOrWhiteSpace(dev.DriverServiceName) &&
                    map.TargetServices.Any(s => dev.DriverServiceName.Equals(s, StringComparison.OrdinalIgnoreCase)))
                {
                    score = normalized.Equals("wdf01000.sys", StringComparison.OrdinalIgnoreCase) ? 0.55 : 0.85;
                    reason = map.Reason;
                }
                else if (map.TargetClasses.Any(c => dev.DeviceClass.Equals(c, StringComparison.OrdinalIgnoreCase)))
                {
                    score = normalized.Equals("wdf01000.sys", StringComparison.OrdinalIgnoreCase) ? 0.40 : 0.72;
                    reason = $"{map.Reason} (Class Match: {dev.DeviceClass})";
                }
            }

            if (score > 0.0)
            {
                candidates.Add(new DriverToPciCandidate(
                    DriverImageName: normalized,
                    DriverServiceName: dev.DriverServiceName,
                    DeviceInstanceId: dev.InstanceId,
                    DeviceFriendlyName: dev.FriendlyName,
                    ConfidenceScore: score,
                    MatchReason: reason));
            }
        }

        candidates.Sort((a, b) => b.ConfidenceScore.CompareTo(a.ConfidenceScore));
        return candidates;
    }

    public Task<RollbackTransaction> ApplyInterruptPolicyAsync(InterruptPolicyUpdateRequest request, CancellationToken ct = default)
        => ApplyInterruptPolicyAsync(request, _expertModeConfirmed, allowGuardrailOverride: false, ct);

    public async Task<RollbackTransaction> ApplyInterruptPolicyAsync(
        InterruptPolicyUpdateRequest request,
        bool expertModeConfirmed,
        bool allowGuardrailOverride = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!expertModeConfirmed)
        {
            throw new InvalidOperationException(
                "PCI IRQ/MSI değişikliği için Uzman Modu (Expert Mode) onayı gereklidir.");
        }

        if (_antiCheatGuard.IsProtectedSessionActive())
        {
            throw new InvalidOperationException(
                "Aktif anti-cheat oturumu tespit edildi. PCI IRQ/MSI değişiklikleri güvenlik için donduruldu.");
        }

        if (_journal is null)
        {
            throw new InvalidOperationException(
                "TransactionalJournal olmadan PCI kayıt defteri değişikliği yapılamaz.");
        }

        IReadOnlyList<PciDeviceIrqInfo> devices = await EnumeratePciDevicesAsync(ct).ConfigureAwait(false);
        PciDeviceIrqInfo? target = devices.FirstOrDefault(d =>
            d.InstanceId.Equals(request.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            throw new KeyNotFoundException($"PCI aygıtı bulunamadı veya sistemden kaldırıldı: '{request.DeviceInstanceId}'.");
        }

        List<ushort>? distinctTargets = request.TargetCpuIndices is { Count: > 0 }
            ? request.TargetCpuIndices.Distinct().ToList()
            : null;

        if (distinctTargets is { Count: > 0 })
        {
            (bool allowed, string? warning) = ValidateAutoPinGuardrail(target, distinctTargets, allowExpertOverride: allowGuardrailOverride);
            if (!allowed)
            {
                throw new InvalidOperationException(warning ?? "Auto-pin guardrail engeli.");
            }
        }

        string baseSubKey = $@"SYSTEM\CurrentControlSet\Enum\{target.InstanceId}\Device Parameters\Interrupt Management";
        string msiSubKey = $@"{baseSubKey}\MessageSignaledInterruptProperties";
        string affinitySubKey = $@"{baseSubKey}\Affinity Policy";
        bool rebootRequired = target.RebootRequired;

        RollbackTransaction tx = await _journal.BeginTransactionAsync(
            title: $"PCI Interrupt Policy: {target.FriendlyName}",
            initiatedBy: "InterruptPolicyService",
            ct).ConfigureAwait(false);

        try
        {
            if (request.EnableMsi.HasValue)
            {
                await _journal.WriteRegistryValueTransactionalAsync(
                    tx.TransactionId,
                    RegistryHive.LocalMachine,
                    msiSubKey,
                    "MSISupported",
                    request.EnableMsi.Value ? 1 : 0,
                    RegistryValueKind.DWord,
                    $"Set MSISupported={(request.EnableMsi.Value ? 1 : 0)} for {target.FriendlyName}",
                    rebootRequired,
                    ct).ConfigureAwait(false);
            }

            if (request.MsiMessageLimit.HasValue && request.MsiMessageLimit.Value > 0)
            {
                await _journal.WriteRegistryValueTransactionalAsync(
                    tx.TransactionId,
                    RegistryHive.LocalMachine,
                    msiSubKey,
                    "MessageNumberLimit",
                    request.MsiMessageLimit.Value,
                    RegistryValueKind.DWord,
                    $"Set MessageNumberLimit={request.MsiMessageLimit.Value} for {target.FriendlyName}",
                    rebootRequired,
                    ct).ConfigureAwait(false);
            }

            if (distinctTargets is { Count: > 0 })
            {
                // Write AssignmentSetOverride BEFORE DevicePolicy=4 so partial state never points to empty mask.
                byte[] maskBytes = EncodeAffinityMask(distinctTargets.Select(u => (int)u).ToList());
                await _journal.WriteRegistryValueTransactionalAsync(
                    tx.TransactionId,
                    RegistryHive.LocalMachine,
                    affinitySubKey,
                    "AssignmentSetOverride",
                    maskBytes,
                    RegistryValueKind.Binary,
                    $"Set AssignmentSetOverride ({Convert.ToHexString(maskBytes)}) for {target.FriendlyName}",
                    rebootRequired,
                    ct).ConfigureAwait(false);

                await _journal.WriteRegistryValueTransactionalAsync(
                    tx.TransactionId,
                    RegistryHive.LocalMachine,
                    affinitySubKey,
                    "DevicePolicy",
                    (int)IrqPolicySpecifiedProcessors,
                    RegistryValueKind.DWord,
                    $"Set DevicePolicy=4 (SpecifiedProcessors) for {target.FriendlyName}",
                    rebootRequired,
                    ct).ConfigureAwait(false);
            }

            if (request.DevicePriority.HasValue)
            {
                await _journal.WriteRegistryValueTransactionalAsync(
                    tx.TransactionId,
                    RegistryHive.LocalMachine,
                    affinitySubKey,
                    "DevicePriority",
                    (int)request.DevicePriority.Value,
                    RegistryValueKind.DWord,
                    $"Set DevicePriority={request.DevicePriority.Value} for {target.FriendlyName}",
                    rebootRequired,
                    ct).ConfigureAwait(false);
            }

            return await _journal.TransitionStateAsync(
                tx.TransactionId,
                rebootRequired ? RollbackState.PendingReboot : RollbackState.Applied,
                null,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _journal.RollbackAsync(tx.TransactionId, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException($"PCI IRQ yazımı başarısız oldu ve otomatik geri alındı: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Reads Interrupt Management properties via SetupDiOpenDevRegKey(DICS_FLAG_GLOBAL, DIREG_DEV, KEY_READ).
    /// Note: SetupDiOpenDevRegKey returns the hardware key ("Device Parameters") directly.
    /// </summary>
    private static void ReadInterruptManagementViaSetupApi(
        IntPtr devInfoSet,
        ref SpDevInfoData devInfoData,
        out bool msiSupported,
        out bool msiEnabled,
        out int msiLimit,
        out uint devicePolicy,
        out uint devicePriority,
        out ulong affinityMask)
    {
        msiSupported = false;
        msiEnabled = false;
        msiLimit = 0;
        devicePolicy = IrqPolicyMachineDefault;
        devicePriority = 0;
        affinityMask = 0;

        IntPtr hKey = SetupDiOpenDevRegKey(devInfoSet, ref devInfoData, DicsFlagGlobal, 0, DiregDev, KeyRead);
        if (hKey == IntPtr.Zero || hKey == InvalidHandleValue)
        {
            return;
        }

        try
        {
            using var safeHandle = new Microsoft.Win32.SafeHandles.SafeRegistryHandle(hKey, ownsHandle: true);
            using RegistryKey hwKey = RegistryKey.FromHandle(safeHandle, RegistryView.Registry64);

            using RegistryKey? msiKey = hwKey.OpenSubKey(@"Interrupt Management\MessageSignaledInterruptProperties", writable: false);
            if (msiKey is not null)
            {
                msiSupported = true;
                object? msiVal = msiKey.GetValue("MSISupported");
                if (msiVal is not null)
                {
                    msiEnabled = Convert.ToInt32(msiVal, CultureInfo.InvariantCulture) != 0;
                }

                object? limitVal = msiKey.GetValue("MessageNumberLimit");
                if (limitVal is not null)
                {
                    msiLimit = Convert.ToInt32(limitVal, CultureInfo.InvariantCulture);
                }
            }

            using RegistryKey? affKey = hwKey.OpenSubKey(@"Interrupt Management\Affinity Policy", writable: false);
            if (affKey is not null)
            {
                object? polVal = affKey.GetValue("DevicePolicy");
                if (polVal is not null)
                {
                    devicePolicy = Convert.ToUInt32(polVal, CultureInfo.InvariantCulture);
                }

                object? prioVal = affKey.GetValue("DevicePriority");
                if (prioVal is not null)
                {
                    devicePriority = Convert.ToUInt32(prioVal, CultureInfo.InvariantCulture);
                }

                object? maskObj = affKey.GetValue("AssignmentSetOverride");
                affinityMask = maskObj switch
                {
                    byte[] maskBytes when maskBytes.Length > 0 => DecodePaddedAffinityBytes(maskBytes),
                    int dword => unchecked((uint)dword),
                    uint udword => udword,
                    long qword => unchecked((ulong)qword),
                    ulong uqword => uqword,
                    _ => 0UL
                };
            }
        }
        catch
        {
            // Read-only probe: ignore permission/format issues on individual devices.
        }
    }

    private static ulong DecodePaddedAffinityBytes(byte[] maskBytes)
    {
        Span<byte> padded = stackalloc byte[8];
        padded.Clear();
        maskBytes.AsSpan(0, Math.Min(8, maskBytes.Length)).CopyTo(padded);
        return BinaryPrimitives.ReadUInt64LittleEndian(padded);
    }

    private static bool IsRebootRequiredClass(string deviceClass, string? serviceName)
    {
        if (deviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("SCSIAdapter", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("Net", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("USB", StringComparison.OrdinalIgnoreCase) ||
            deviceClass.Equals("HDC", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(serviceName) &&
            (serviceName.Contains("nvme", StringComparison.OrdinalIgnoreCase) ||
             serviceName.Contains("xhci", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static string? ResolveServiceImageName(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return null;
        }

        try
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? svcKey = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", false);
            string? imagePath = svcKey?.GetValue("ImagePath")?.ToString();
            return string.IsNullOrWhiteSpace(imagePath) ? null : Path.GetFileName(imagePath);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetDeviceInstanceId(IntPtr devInfoSet, ref SpDevInfoData devInfoData)
    {
        char[] buffer = new char[512];
        unsafe
        {
            fixed (char* ptr = buffer)
            {
                if (SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfoData, ptr, (uint)buffer.Length, out uint required))
                {
                    int len = Array.IndexOf(buffer, '\0');
                    return len >= 0 ? new string(buffer, 0, len) : new string(buffer, 0, (int)Math.Min(required, (uint)buffer.Length));
                }
            }
        }
        return null;
    }

    private static string? GetDevicePropertyString(IntPtr devInfoSet, ref SpDevInfoData devInfoData, uint property)
    {
        byte[] buffer = new byte[1024];
        unsafe
        {
            fixed (byte* ptr = buffer)
            {
                if (SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, property, out _, ptr, (uint)buffer.Length, out uint required))
                {
                    int byteLen = (int)Math.Min(required, (uint)buffer.Length);
                    if (byteLen >= 2)
                    {
                        string str = System.Text.Encoding.Unicode.GetString(buffer, 0, byteLen);
                        int nullIdx = str.IndexOf('\0');
                        return nullIdx >= 0 ? str[..nullIdx] : str;
                    }
                }
            }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;    // +0
        public Guid ClassGuid; // +4
        public uint DevInst;   // +20
        public nuint Reserved; // +24 (total 32 bytes on x64)
    }

    [LibraryImport("setupapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr SetupDiGetClassDevsW(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SpDevInfoData deviceInfoData);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        char* deviceInstanceId,
        uint deviceInstanceIdSize,
        out uint requiredSize);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        byte* propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    private static partial IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        uint scope,
        uint hwProfile,
        uint keyType,
        uint samDesired);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
