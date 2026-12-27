using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;

namespace LatencyForge.UI.ViewModels;

public sealed class CoreSelectItem : ObservableObject
{
    private bool _isSelected;

    public ushort LogicalIndex { get; }
    public string Label { get; }
    public string Badge { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public CoreSelectItem(LogicalCpuInfo info, CpuTopologySnapshot topology)
    {
        LogicalIndex = info.LogicalIndex;
        Label = $"CPU {info.LogicalIndex}";
        string smt = info.IsSmtSibling ? "SMT" : "FİZ";
        Badge = topology.HasHybridCores
            ? (info.EfficiencyClass > 0 ? $"P·{smt}" : $"E·{smt}")
            : (topology.CcdCount > 1 ? $"CCD{info.CcdIndex}·{smt}" : smt);
    }
}

public sealed class PciDeviceRowViewModel : ObservableObject
{
    public PciDeviceIrqInfo Device { get; }
    public string FriendlyName => Device.FriendlyName;
    public string DriverImageName => Device.DriverImageName ?? Device.DriverServiceName ?? "-";
    public string DeviceClass => Device.DeviceClass;
    public string MsiStatusText => Device.MsiEnabled
        ? $"MSI-X Aktif (Limit: {Device.MsiMessageLimit})"
        : (Device.MsiSupported ? "MSI Destekli (Kapalı)" : "Line-Based IRQ");
    public string DevicePolicyText => Device.DevicePolicy switch
    {
        0 => "0 - Varsayılan",
        1 => "1 - Tüm Yakın İşlemciler",
        2 => "2 - Tek İşlemci",
        3 => "3 - Tüm İşlemciler",
        4 => "4 - Belirtilen Çekirdekler (Override)",
        5 => "5 - Çoklu Kuyruk (Spread Messages)",
        _ => Device.DevicePolicy.ToString()
    };
    public string AssignmentOverrideText => Device.AssignedCpuIndices.Count > 0
        ? string.Join(", ", Device.AssignedCpuIndices.Select(c => $"CPU {c}"))
        : "Otomatik";
    public string ConfidenceBadge { get; }
    public bool IsMultiQueueGuarded { get; }
    public bool RebootRequired => Device.RebootRequired;

    public PciDeviceRowViewModel(PciDeviceIrqInfo device, double? matchConfidence = null)
    {
        Device = device;
        ConfidenceBadge = matchConfidence.HasValue
            ? $"Eşleşme %{matchConfidence.Value * 100:F0}"
            : (!string.IsNullOrWhiteSpace(device.DriverImageName) ? "Doğrudan PCI" : "Sınıf Eşleşmesi");

        IsMultiQueueGuarded = device.DevicePolicy == 5 ||
                              device.DeviceClass.Contains("NVMe", StringComparison.OrdinalIgnoreCase) ||
                              device.FriendlyName.Contains("NVMe", StringComparison.OrdinalIgnoreCase) ||
                              device.FriendlyName.Contains("xHCI", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ProcessRowViewModel : ObservableObject
{
    public ProcessInfoDto Process { get; }
    public uint ProcessId => Process.ProcessId;
    public string ProcessName => Process.ProcessName;
    public double WorkingSetMb => Process.WorkingSetMb;
    public bool IsProtected => Process.AntiCheat.IsProtected;
    public string ProtectionBadge => IsProtected ? "Korumalı - Dokunulmaz" : "Standart";
    public string ScheduleModeText => Process.CurrentScheduleMode switch
    {
        ProcessScheduleMode.CpuSets => "CPU Sets",
        ProcessScheduleMode.EcoQoS => "EcoQoS",
        ProcessScheduleMode.HardAffinity => "Hard Affinity",
        _ => "Varsayılan"
    };
    public string AssignedCpusDisplay { get; }

    public ProcessRowViewModel(ProcessInfoDto process, int totalLogicalCpus = 0)
    {
        Process = process;
        if (IsProtected)
        {
            AssignedCpusDisplay = "Korumalı";
        }
        else if (process.AssignedCpuIndices.Count > 0)
        {
            AssignedCpusDisplay = process.AssignedCpuIndices.Count <= 4
                ? string.Join(", ", process.AssignedCpuIndices.Select(c => $"CPU {c}"))
                : $"{process.AssignedCpuIndices.Count} çekirdek";
        }
        else
        {
            int maxIdx = Math.Max(0, (totalLogicalCpus > 0 ? totalLogicalCpus : Environment.ProcessorCount) - 1);
            AssignedCpusDisplay = $"Tümü (0–{maxIdx})";
        }
    }
}

public sealed class ProcessRuleItemViewModel : ObservableObject
{
    private bool _enabled;

    public ProcessRule Rule { get; private set; }
    public string RuleId => Rule.RuleId;
    public string ProcessNamePattern => Rule.ProcessNamePattern;
    public string ModeDisplay => Rule.ScheduleMode switch
    {
        ProcessScheduleMode.CpuSets => "CPU Sets (Varsayılan)",
        ProcessScheduleMode.EcoQoS => "EcoQoS (Verimlilik)",
        ProcessScheduleMode.HardAffinity => "Hard Affinity (Uzman)",
        _ => Rule.ScheduleMode.ToString()
    };
    public string TargetCpusDisplay => Rule.TargetCpuIndices.Count > 0
        ? string.Join(", ", Rule.TargetCpuIndices.Select(c => $"CPU {c}"))
        : "Otomatik";
    public string Notes => Rule.Notes ?? "-";

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (SetProperty(ref _enabled, value))
            {
                Rule = Rule with { Enabled = value };
            }
        }
    }

    public ProcessRuleItemViewModel(ProcessRule rule)
    {
        Rule = rule;
        _enabled = rule.Enabled;
    }
}

public sealed class CpuAssignmentViewModel : ObservableObject
{
    private readonly BrokerIpcClient _brokerClient;
    private readonly Action<string> _setStatus;
    private readonly Action _onTransactionsChanged;

    private bool _expertModeEnabled;
    private bool _isAntiCheatActive;
    private string _driverFilterText = string.Empty;
    private PciDeviceRowViewModel? _selectedPciDevice;
    private ProcessRowViewModel? _selectedProcess;
    private string _newRuleProcessPattern = string.Empty;
    private ProcessScheduleMode _newRuleMode = ProcessScheduleMode.CpuSets;
    private string _newRuleNotes = string.Empty;
    private bool _enableMsiChecked = true;

    public ObservableCollection<PciDeviceRowViewModel> PciDevices { get; } = new();
    public ObservableCollection<CoreSelectItem> SelectableCores { get; } = new();
    public ObservableCollection<ProcessRowViewModel> RunningProcesses { get; } = new();
    public ObservableCollection<ProcessRuleItemViewModel> Rules { get; } = new();

    public IReadOnlyList<ProcessScheduleMode> AvailableScheduleModes { get; } =
    [
        ProcessScheduleMode.CpuSets,
        ProcessScheduleMode.EcoQoS,
        ProcessScheduleMode.HardAffinity
    ];

    public bool ExpertModeEnabled
    {
        get => _expertModeEnabled;
        set
        {
            if (SetProperty(ref _expertModeEnabled, value))
            {
                (ApplyIrqPolicyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsAntiCheatActive
    {
        get => _isAntiCheatActive;
        set
        {
            if (SetProperty(ref _isAntiCheatActive, value))
            {
                (ApplyIrqPolicyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string DriverFilterText
    {
        get => _driverFilterText;
        set => SetProperty(ref _driverFilterText, value);
    }

    public PciDeviceRowViewModel? SelectedPciDevice
    {
        get => _selectedPciDevice;
        set
        {
            if (SetProperty(ref _selectedPciDevice, value))
            {
                SyncCoreCheckboxesFromDevice(value);
                (ApplyIrqPolicyCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public ProcessRowViewModel? SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetProperty(ref _selectedProcess, value) && value is not null && !value.IsProtected)
            {
                NewRuleProcessPattern = value.ProcessName;
            }
        }
    }

    public bool EnableMsiChecked
    {
        get => _enableMsiChecked;
        set => SetProperty(ref _enableMsiChecked, value);
    }

    public string NewRuleProcessPattern
    {
        get => _newRuleProcessPattern;
        set => SetProperty(ref _newRuleProcessPattern, value);
    }

    public ProcessScheduleMode NewRuleMode
    {
        get => _newRuleMode;
        set => SetProperty(ref _newRuleMode, value);
    }

    public string NewRuleNotes
    {
        get => _newRuleNotes;
        set => SetProperty(ref _newRuleNotes, value);
    }

    public ICommand RefreshAllCommand { get; }
    public ICommand ApplyIrqPolicyCommand { get; }
    public ICommand AddRuleCommand { get; }
    public ICommand DeleteRuleCommand { get; }
    public ICommand ApplyRuleCommand { get; }

    public CpuAssignmentViewModel(
        BrokerIpcClient brokerClient,
        Action<string> setStatus,
        Action onTransactionsChanged)
    {
        _brokerClient = brokerClient;
        _setStatus = setStatus;
        _onTransactionsChanged = onTransactionsChanged;

        RefreshAllCommand = new AsyncRelayCommand(RefreshAsync);
        ApplyIrqPolicyCommand = new AsyncRelayCommand(ApplyIrqPolicyAsync, CanApplyIrqPolicy);
        AddRuleCommand = new RelayCommand(AddRule);
        DeleteRuleCommand = new RelayCommand<ProcessRuleItemViewModel>(DeleteRule);
        ApplyRuleCommand = new AsyncRelayCommand<ProcessRuleItemViewModel>(ApplyRuleAsync);

        LoadLocalRules();
    }

    public void ApplyTopology(CpuTopologySnapshot topology)
    {
        SelectableCores.Clear();
        foreach (var cpu in topology.LogicalCpus)
        {
            SelectableCores.Add(new CoreSelectItem(cpu, topology));
        }
    }

    public async Task RefreshAsync()
    {
        var pciList = await _brokerClient.ListPciDevicesAsync();
        PciDevices.Clear();

        if (pciList.Count == 0)
        {
            // Provide clear read-only placeholder entries when broker hasn't dumped PCI devices yet
            foreach (var sample in CreateSamplePciDevices())
            {
                PciDevices.Add(new PciDeviceRowViewModel(sample));
            }
        }
        else
        {
            foreach (var dev in pciList)
            {
                PciDevices.Add(new PciDeviceRowViewModel(dev));
            }
        }

        if (SelectedPciDevice is null && PciDevices.Count > 0)
        {
            SelectedPciDevice = PciDevices[0];
        }

        var processes = await _brokerClient.ListProcessesAsync();
        RunningProcesses.Clear();
        bool antiCheatDetected = false;
        foreach (var p in processes)
        {
            if (p.AntiCheat.DetectedAntiCheats.Any(a =>
                    a.Contains("vgk", StringComparison.OrdinalIgnoreCase) ||
                    a.Contains("vgc", StringComparison.OrdinalIgnoreCase) ||
                    a.Contains("easyanticheat", StringComparison.OrdinalIgnoreCase) ||
                    a.Contains("battleye", StringComparison.OrdinalIgnoreCase) ||
                    a.Contains("faceit", StringComparison.OrdinalIgnoreCase)))
            {
                antiCheatDetected = true;
            }

            RunningProcesses.Add(new ProcessRowViewModel(p, SelectableCores.Count));
        }

        IsAntiCheatActive = antiCheatDetected;
    }

    public async Task PreselectDriverAsync(string driverName)
    {
        DriverFilterText = driverName;

        // First try broker resolution for confidence score
        var candidates = await _brokerClient.ResolveDriverToPciAsync(driverName);
        if (candidates.Count > 0)
        {
            var top = candidates.OrderByDescending(c => c.ConfidenceScore).First();
            var match = PciDevices.FirstOrDefault(d =>
                d.Device.InstanceId.Equals(top.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedPciDevice = match;
                _setStatus($"'{driverName}' sürücüsü '{match.FriendlyName}' PCI aygıtıyla eşleştirildi (Güven: %{top.ConfidenceScore * 100:F0}).");
                return;
            }
        }

        // Local name match fallback
        var localMatch = PciDevices.FirstOrDefault(d =>
            (d.Device.DriverImageName?.Contains(driverName, StringComparison.OrdinalIgnoreCase) ?? false) ||
            (d.Device.DriverServiceName?.Contains(Path.GetFileNameWithoutExtension(driverName), StringComparison.OrdinalIgnoreCase) ?? false));

        if (localMatch is not null)
        {
            SelectedPciDevice = localMatch;
            _setStatus($"'{driverName}' için '{localMatch.FriendlyName}' seçildi.");
        }
        else
        {
            _setStatus($"'{driverName}' için doğrudan PCI eşleşmesi bulunamadı; listeden ilgili aygıtı manuel seçebilirsiniz.");
        }
    }

    private void SyncCoreCheckboxesFromDevice(PciDeviceRowViewModel? device)
    {
        if (device is null)
        {
            return;
        }

        EnableMsiChecked = device.Device.MsiEnabled || device.Device.MsiSupported;
        var assigned = device.Device.AssignedCpuIndices.ToHashSet();
        foreach (var core in SelectableCores)
        {
            core.IsSelected = assigned.Contains(core.LogicalIndex);
        }
    }

    private bool CanApplyIrqPolicy() =>
        ExpertModeEnabled && !IsAntiCheatActive && SelectedPciDevice is not null;

    private async Task ApplyIrqPolicyAsync()
    {
        if (SelectedPciDevice is null)
        {
            return;
        }

        var selectedCpus = SelectableCores.Where(c => c.IsSelected).Select(c => c.LogicalIndex).ToList();
        if (SelectedPciDevice.IsMultiQueueGuarded && selectedCpus.Count == 1)
        {
            _setStatus("Çoklu kuyruk koruması (Multi-Queue Guardrail): NVMe / xHCI / Spread aygıtları tek çekirdeğe sabitlenemez.");
            return;
        }

        try
        {
            if (!await _brokerClient.PingAsync())
            {
                string msg = "Yönetici Broker bağlı değil. IRQ/MSI-X değişikliği uygulamak için önce üst çubuktan 'Yönetici Broker Başlat' butonuna tıklayın.";
                _setStatus(msg);
                MessageBox.Show(msg, "LatencyForge — Broker Gerekli", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var req = new InterruptPolicyUpdateRequest(
                DeviceInstanceId: SelectedPciDevice.Device.InstanceId,
                EnableMsi: EnableMsiChecked,
                MsiMessageLimit: SelectedPciDevice.Device.MsiMessageLimit > 0 ? SelectedPciDevice.Device.MsiMessageLimit : null,
                TargetCpuIndices: selectedCpus.Count > 0 ? selectedCpus : null,
                DevicePriority: null,
                CreateRollbackEntry: true);

            var tx = await _brokerClient.ApplyInterruptPolicyAsync(
                req,
                expertModeConfirmed: ExpertModeEnabled,
                allowGuardrailOverride: false);
            _setStatus($"IRQ/MSI-X politikası WAL kaydıyla uygulandı (İşlem: {tx.TransactionId}, Durum: {tx.State}).");
            _onTransactionsChanged();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _setStatus($"IRQ politikası uygulanamadı: {ex.Message}");
        }
    }

    private void AddRule()
    {
        string pattern = NewRuleProcessPattern.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            _setStatus("Kural eklemek için süreç adı (örn. discord.exe) girin.");
            return;
        }

        if (NewRuleMode == ProcessScheduleMode.HardAffinity && !ExpertModeEnabled)
        {
            _setStatus("Hard Affinity modu yalnızca Uzman Modu açıkken eklenebilir. Varsayılan olarak CPU Sets önerilir.");
            return;
        }

        var selectedCpus = SelectableCores.Where(c => c.IsSelected).Select(c => c.LogicalIndex).ToList();
        var rule = new ProcessRule(
            RuleId: Guid.NewGuid().ToString("N")[..8],
            ProcessNamePattern: pattern,
            ExecutablePathPattern: null,
            ScheduleMode: NewRuleMode,
            TargetCpuIndices: selectedCpus,
            EnableEcoQoS: NewRuleMode == ProcessScheduleMode.EcoQoS,
            PriorityClass: null,
            Enabled: true,
            Notes: string.IsNullOrWhiteSpace(NewRuleNotes) ? "Kullanıcı kuralı" : NewRuleNotes.Trim());

        Rules.Add(new ProcessRuleItemViewModel(rule));
        SaveLocalRules();
        NewRuleProcessPattern = string.Empty;
        NewRuleNotes = string.Empty;
        _setStatus($"'{pattern}' için {rule.ScheduleMode} kuralı eklendi ve kaydedildi.");
    }

    private void DeleteRule(ProcessRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        Rules.Remove(item);
        SaveLocalRules();
        _setStatus($"'{item.ProcessNamePattern}' kuralı silindi.");
    }

    private async Task ApplyRuleAsync(ProcessRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SaveLocalRules();
        try
        {
            await _brokerClient.ApplyProcessRuleAsync(item.Rule);
            _setStatus($"'{item.ProcessNamePattern}' kuralı canlı olarak Broker üzerinden uygulandı.");
        }
        catch (Exception ex)
        {
            _setStatus(ex.Message);
        }
    }

    private string GetWritableRulesPath()
    {
        try
        {
            string? dir = Path.GetDirectoryName(IpcConstants.DefaultRulesFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                return IpcConstants.DefaultRulesFilePath;
            }
        }
        catch
        {
            // Fallback to LocalAppData when non-elevated
        }

        string fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LatencyForge");
        Directory.CreateDirectory(fallbackDir);
        return Path.Combine(fallbackDir, "process-rules.json");
    }

    private void LoadLocalRules()
    {
        string[] candidates =
        [
            IpcConstants.DefaultRulesFilePath,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LatencyForge", "process-rules.json")
        ];

        foreach (string path in candidates)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<List<ProcessRule>>(File.ReadAllText(path), IpcJsonOptions.Default);
                if (loaded is not null)
                {
                    Rules.Clear();
                    foreach (var r in loaded)
                    {
                        Rules.Add(new ProcessRuleItemViewModel(r));
                    }

                    return;
                }
            }
            catch
            {
                // Try next
            }
        }
    }

    private void SaveLocalRules()
    {
        try
        {
            string path = GetWritableRulesPath();
            var list = Rules.Select(r => r.Rule).ToList();
            File.WriteAllText(path, JsonSerializer.Serialize(list, IpcJsonOptions.Default));
        }
        catch
        {
            // Ignore write errors in read-only sandbox
        }
    }

    private static IReadOnlyList<PciDeviceIrqInfo> CreateSamplePciDevices() =>
    [
        new("PCI\\VEN_10DE&DEV_2684\\0000", "NVIDIA GeForce GPU (Önizleme — Broker Bekleniyor)", "Display", "nvlddmkm", "nvlddmkm.sys", "PCI Bus 1, Dev 0, Func 0", true, true, 1, 1, 0, 2, 0, Array.Empty<ushort>(), true),
        new("PCI\\VEN_8086&DEV_15F3\\0000", "Intel Ethernet Controller (Önizleme)", "Net", "e2fnexpress", "ndis.sys", "PCI Bus 4, Dev 0, Func 0", true, true, 4, 8, 5, 2, 0, Array.Empty<ushort>(), true),
        new("PCI\\VEN_144D&DEV_A80A\\0000", "NVMe SSD Denetleyici (Çoklu Kuyruk)", "SCSIAdapter", "stornvme", "stornvme.sys", "PCI Bus 2, Dev 0, Func 0", true, true, 16, 32, 5, 2, 0, Array.Empty<ushort>(), true)
    ];
}
