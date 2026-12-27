using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Correlation;
using LatencyForge.Core.Export;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;
using Microsoft.Win32;

namespace LatencyForge.UI.ViewModels;

public sealed record SavedBundleItem(string FilePath, string FileName, DateTime LastWriteLocal, string DisplayLabel);

public sealed class FindingCardViewModel : ObservableObject
{
    public RootCauseFinding Finding { get; }
    public string Title => Finding.Title;
    public string Category => Finding.Category;
    public FindingSeverity Severity => Finding.Severity;
    public string EvidenceSummary => Finding.EvidenceSummary;
    public string RecommendedAction => Finding.RecommendedAction;
    public string ConfidenceDisplay => $"Güven: %{Finding.ConfidenceScore * 100:F0}";
    public string ActionButtonText { get; }
    public ICommand NavigateCommand { get; }

    public FindingCardViewModel(RootCauseFinding finding, Action<int, string?> navigateAction)
    {
        Finding = finding;
        (int targetTab, ActionButtonText) = finding.Category.ToUpperInvariant() switch
        {
            "DPC" or "ISR" or "IRQ" or "GPU" or "NETWORK" => (2, "CPU Atama Merkezine Git"),
            "POWER" or "OS" or "DRIVER" or "STORAGE" => (3, "Windows Optimizasyona Git"),
            _ => (2, "İlgili Sekmeye Git")
        };

        NavigateCommand = new RelayCommand(() => navigateAction(targetTab, finding.AffectedDriverOrComponent));
    }
}

public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly Action<int, string?> _navigateAction;
    private readonly Action<string> _setStatus;
    private readonly IRootCauseCorrelator _correlator;
    private readonly ISessionDiffEngine _diffEngine;
    private readonly ReportExporter _reportExporter;

    private SessionSnapshot _currentSnapshot = CollectorIpcClient.OfflineSnapshot();
    private CpuTopologySnapshot _currentTopology = BrokerIpcClient.CreateFallbackTopology();
    private SessionSnapshot? _baselineSnapshot;
    private SessionSnapshot? _candidateSnapshot;
    private SessionDiffReport? _lastDiffReport;

    private string _baselinePath = "Baz oturum (JSON) seçilmedi";
    private string _candidatePath = "Aday oturum (JSON) seçilmedi";
    private string _diffVerdict = "Karşılaştırma hazır — iki oturum JSON dosyası yükleyin.";
    private string _diffSummary = "Önce/Sonra A/B ölçümü ile ortalama FPS, %1 Low, P99 kare süresi ve Max DPC farklarını objektif olarak doğrulayın.";

    public ObservableCollection<FindingCardViewModel> Findings { get; } = new();
    public ObservableCollection<MetricDelta> MetricDeltas { get; } = new();
    public ObservableCollection<SavedBundleItem> SavedBundles { get; } = new();

    private SavedBundleItem? _selectedSavedBundle;
    public SavedBundleItem? SelectedSavedBundle
    {
        get => _selectedSavedBundle;
        set => SetProperty(ref _selectedSavedBundle, value);
    }

    public bool HasNoFindings => Findings.Count == 0;

    public bool HasFrameMetrics => _currentSnapshot.FrameMetrics is not null;
    public string FrameProcessName => _currentSnapshot.FrameMetrics?.ProcessName ?? "PresentMon oturumu bekleniyor";
    public string FramePresentMode => _currentSnapshot.FrameMetrics?.PresentMode ?? "-";
    public string AvgFpsDisplay => _currentSnapshot.FrameMetrics is { } fm ? $"{fm.AverageFps:F1}" : "-";
    public string OnePercentLowDisplay => _currentSnapshot.FrameMetrics is { } fm ? $"{fm.OnePercentLowFps:F1}" : "-";
    public string PointOnePercentLowDisplay => _currentSnapshot.FrameMetrics is { } fm ? $"{fm.PointOnePercentLowFps:F1}" : "-";
    public string P99FrameMsDisplay => _currentSnapshot.FrameMetrics is { } fm ? $"{fm.P99FrameTimeMs:F2} ms" : "-";
    public string P999FrameMsDisplay => _currentSnapshot.FrameMetrics is { } fm ? $"{fm.P999FrameTimeMs:F2} ms" : "-";
    public string DisplayVsSubmittedDisplay => _currentSnapshot.FrameMetrics is { } fm
        ? $"Görüntü Gecikmesi: {fm.DisplayLatencyMs:F2} ms  |  CPU: {fm.CpuBusyMs:F2} ms  |  GPU: {fm.GpuBusyMs:F2} ms  |  Düşen Kare: {fm.DroppedFrames}"
        : "PresentMon bağlı olduğunda görüntülenen vs gönderilen (Display vs Submitted) kare verileri burada görünür.";

    public string BaselinePath { get => _baselinePath; set => SetProperty(ref _baselinePath, value); }
    public string CandidatePath { get => _candidatePath; set => SetProperty(ref _candidatePath, value); }
    public string DiffVerdict { get => _diffVerdict; set => SetProperty(ref _diffVerdict, value); }
    public string DiffSummary { get => _diffSummary; set => SetProperty(ref _diffSummary, value); }

    public ICommand LoadBaselineCommand { get; }
    public ICommand LoadCandidateCommand { get; }
    public ICommand CompareSessionsCommand { get; }
    public ICommand ExportJsonCommand { get; }
    public ICommand ExportMarkdownCommand { get; }
    public ICommand ExportCsvCommand { get; }
    public ICommand RefreshSavedBundlesCommand { get; }
    public ICommand LoadSavedBundleCommand { get; }

    public DiagnosticsViewModel(
        Action<int, string?> navigateAction,
        Action<string> setStatus,
        IRootCauseCorrelator? correlator = null,
        ISessionDiffEngine? diffEngine = null,
        ReportExporter? reportExporter = null)
    {
        _navigateAction = navigateAction;
        _setStatus = setStatus;
        _correlator = correlator ?? new RootCauseCorrelator();
        _diffEngine = diffEngine ?? new SessionDiffEngine();
        _reportExporter = reportExporter ?? new ReportExporter();

        LoadBaselineCommand = new RelayCommand(LoadBaseline);
        LoadCandidateCommand = new RelayCommand(LoadCandidate);
        CompareSessionsCommand = new RelayCommand(CompareSessions);
        ExportJsonCommand = new RelayCommand(ExportJson);
        ExportMarkdownCommand = new RelayCommand(ExportMarkdown);
        ExportCsvCommand = new RelayCommand(ExportCsv);
        RefreshSavedBundlesCommand = new RelayCommand(RefreshSavedBundles);
        LoadSavedBundleCommand = new RelayCommand(LoadSelectedSavedBundle);

        RefreshSavedBundles();
    }

    public void RefreshSavedBundles()
    {
        SavedBundles.Clear();
        try
        {
            string dir = IpcConstants.DefaultBundlesDirectory;
            if (!Directory.Exists(dir))
            {
                return;
            }

            foreach (string path in Directory.EnumerateFiles(dir, "*.json")
                         .OrderByDescending(File.GetLastWriteTimeUtc)
                         .Take(30))
            {
                var dt = File.GetLastWriteTime(path);
                string name = Path.GetFileName(path);
                SavedBundles.Add(new SavedBundleItem(path, name, dt, $"{dt:dd.MM.yyyy HH:mm:ss} — {name}"));
            }

            SelectedSavedBundle = SavedBundles.FirstOrDefault();
        }
        catch
        {
            // Ignore unreadable directory
        }
    }

    private void LoadSelectedSavedBundle()
    {
        if (SelectedSavedBundle is null || !File.Exists(SelectedSavedBundle.FilePath))
        {
            _setStatus("Yüklenecek kayıtlı Kara Kutu raporu bulunamadı.");
            return;
        }

        try
        {
            string json = File.ReadAllText(SelectedSavedBundle.FilePath);
            using var doc = JsonDocument.Parse(json);
            SessionSnapshot? snap = null;
            if (doc.RootElement.TryGetProperty("Snapshot", out var snapElem) ||
                doc.RootElement.TryGetProperty("snapshot", out snapElem))
            {
                snap = JsonSerializer.Deserialize<SessionSnapshot>(snapElem.GetRawText(), IpcJsonOptions.Default);
            }
            else
            {
                snap = JsonSerializer.Deserialize<SessionSnapshot>(json, IpcJsonOptions.Default);
            }

            if (snap is null)
            {
                _setStatus("Kayıtlı rapor geçerli bir oturum verisi içermiyor.");
                return;
            }

            UpdateFromSnapshot(snap, _currentTopology);
            _setStatus($"Kayıtlı Kara Kutu raporu yüklendi: {SelectedSavedBundle.FileName}");
        }
        catch (Exception ex)
        {
            _setStatus($"Rapor yükleme hatası: {ex.Message}");
        }
    }

    public void UpdateFromSnapshot(
        SessionSnapshot snapshot,
        CpuTopologySnapshot? topology = null,
        IReadOnlyList<PciDeviceIrqInfo>? pciDevices = null)
    {
        _currentSnapshot = snapshot;
        if (topology is not null)
        {
            _currentTopology = topology;
        }

        OnPropertyChanged(nameof(HasFrameMetrics));
        OnPropertyChanged(nameof(FrameProcessName));
        OnPropertyChanged(nameof(FramePresentMode));
        OnPropertyChanged(nameof(AvgFpsDisplay));
        OnPropertyChanged(nameof(OnePercentLowDisplay));
        OnPropertyChanged(nameof(PointOnePercentLowDisplay));
        OnPropertyChanged(nameof(P99FrameMsDisplay));
        OnPropertyChanged(nameof(P999FrameMsDisplay));
        OnPropertyChanged(nameof(DisplayVsSubmittedDisplay));

        IReadOnlyList<RootCauseFinding> findings = _correlator.Analyze(snapshot, _currentTopology, pciDevices);

        Findings.Clear();
        foreach (var f in findings)
        {
            Findings.Add(new FindingCardViewModel(f, _navigateAction));
        }

        OnPropertyChanged(nameof(HasNoFindings));
    }

    private void LoadBaseline()
    {
        if (TryLoadSnapshotFromDialog("Baz (Baseline) Oturum JSON Seç", out string path, out var snap))
        {
            _baselineSnapshot = snap;
            BaselinePath = Path.GetFileName(path);
            _setStatus($"Baz oturum yüklendi: {BaselinePath}");
            if (_candidateSnapshot is not null)
            {
                CompareSessions();
            }
        }
    }

    private void LoadCandidate()
    {
        if (TryLoadSnapshotFromDialog("Aday (Candidate) Oturum JSON Seç", out string path, out var snap))
        {
            _candidateSnapshot = snap;
            CandidatePath = Path.GetFileName(path);
            _setStatus($"Aday oturum yüklendi: {CandidatePath}");
            if (_baselineSnapshot is not null)
            {
                CompareSessions();
            }
        }
    }

    private bool TryLoadSnapshotFromDialog(string title, out string path, out SessionSnapshot? snapshot)
    {
        path = string.Empty;
        snapshot = null;

        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "LatencyForge JSON (*.json)|*.json|Tüm Dosyalar (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true)
        {
            return false;
        }

        try
        {
            string json = File.ReadAllText(dialog.FileName);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Snapshot", out var snapElem) ||
                doc.RootElement.TryGetProperty("snapshot", out snapElem))
            {
                snapshot = JsonSerializer.Deserialize<SessionSnapshot>(snapElem.GetRawText(), IpcJsonOptions.Default);
            }
            else
            {
                snapshot = JsonSerializer.Deserialize<SessionSnapshot>(json, IpcJsonOptions.Default);
            }

            if (snapshot is null)
            {
                _setStatus("Seçilen JSON dosyası geçerli bir SessionSnapshot içermiyor.");
                return false;
            }

            path = dialog.FileName;
            return true;
        }
        catch (Exception ex)
        {
            _setStatus($"JSON okuma hatası: {ex.Message}");
            return false;
        }
    }

    private void CompareSessions()
    {
        if (_baselineSnapshot is null || _candidateSnapshot is null)
        {
            _setStatus("Karşılaştırma için hem Baz hem de Aday oturum JSON dosyası seçilmelidir.");
            return;
        }

        var baseFindings = _correlator.Analyze(_baselineSnapshot, _currentTopology);
        var candFindings = _correlator.Analyze(_candidateSnapshot, _currentTopology);
        SessionDiffReport report = _diffEngine.Compare(_baselineSnapshot, _candidateSnapshot, baseFindings, candFindings);

        _lastDiffReport = report;
        DiffVerdict = report.OverallVerdict;
        DiffSummary = report.Summary;

        MetricDeltas.Clear();
        foreach (var d in report.MetricDeltas)
        {
            MetricDeltas.Add(d);
        }

        _setStatus($"A/B karşılaştırması tamamlandı: {report.OverallVerdict}");
    }

    private FlightRecorderBundle BuildCurrentBundle() => new(
        BundleId: $"ui-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}",
        SchemaVersion: "1.0",
        CreatedAtUtc: DateTimeOffset.UtcNow,
        MachineName: Environment.MachineName,
        OsVersion: Environment.OSVersion.VersionString,
        CpuTopology: _currentTopology,
        Snapshot: _currentSnapshot,
        StutterEvents: _currentSnapshot.RecentStutters,
        Findings: Findings.Select(f => f.Finding).ToArray(),
        AppliedTweaks: Array.Empty<OptimizerTweakState>(),
        Notes: "LatencyForge.UI üzerinden dışa aktarıldı");

    private void ExportJson()
    {
        var dlg = new SaveFileDialog
        {
            Title = "JSON Raporunu Kaydet",
            Filter = "JSON Dosyası (*.json)|*.json",
            FileName = $"LatencyForge_Rapor_{DateTime.Now:yyyyMMdd_HHmmss}.json"
        };
        if (dlg.ShowDialog() == true)
        {
            string json = _reportExporter.SerializeBundleToJson(BuildCurrentBundle());
            File.WriteAllText(dlg.FileName, json, new UTF8Encoding(false));
            _setStatus($"JSON raporu kaydedildi: {dlg.FileName}");
        }
    }

    private void ExportMarkdown()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Markdown Raporunu Kaydet",
            Filter = "Markdown Dosyası (*.md)|*.md",
            FileName = $"LatencyForge_Rapor_{DateTime.Now:yyyyMMdd_HHmmss}.md"
        };
        if (dlg.ShowDialog() == true)
        {
            string md = _reportExporter.BuildMarkdownSummary(BuildCurrentBundle(), _lastDiffReport);
            File.WriteAllText(dlg.FileName, md, new UTF8Encoding(false));
            _setStatus($"Markdown raporu kaydedildi: {dlg.FileName}");
        }
    }

    private void ExportCsv()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Sürücü DPC/ISR CSV Dışa Aktar",
            Filter = "CSV Dosyası (*.csv)|*.csv",
            FileName = $"LatencyForge_Suruculer_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            string csv = _reportExporter.BuildDriversCsv(_currentSnapshot.DriverStats);
            File.WriteAllText(dlg.FileName, csv, new UTF8Encoding(false));
            _setStatus($"CSV tablosu kaydedildi: {dlg.FileName}");
        }
    }
}
