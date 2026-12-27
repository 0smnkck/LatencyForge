using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;
using LatencyForge.UI.Services;

namespace LatencyForge.UI.ViewModels;

public sealed class RollbackTransactionViewModel : ObservableObject
{
    public RollbackTransaction Transaction { get; }
    public string TransactionId => Transaction.TransactionId;
    public string Title => Transaction.Title;
    public string InitiatedBy => Transaction.InitiatedBy;
    public RollbackState State => Transaction.State;
    public DateTimeOffset CreatedAtLocal => Transaction.CreatedAtUtc.ToLocalTime();
    public string CreatedAtDisplay => CreatedAtLocal.ToString("yyyy-MM-dd HH:mm:ss");
    public int OperationCount => Transaction.Operations.Count;
    public bool RequiresReboot => Transaction.Operations.Any(o => o.RequiresReboot);
    public string RebootBadge => RequiresReboot ? "Yeniden Başlatma" : "Anlık";
    public bool CanRollback => State != RollbackState.RolledBack;
    public string ErrorMessage => Transaction.ErrorMessage ?? "-";

    public ICommand RollbackCommand { get; }

    public RollbackTransactionViewModel(
        RollbackTransaction transaction,
        Func<RollbackTransactionViewModel, Task> onRollback)
    {
        Transaction = transaction;
        RollbackCommand = new AsyncRelayCommand(() => onRollback(this), () => CanRollback);
    }
}

public sealed class RollbackViewModel : ObservableObject
{
    private readonly BrokerIpcClient _brokerClient;
    private readonly Action<string> _setStatus;
    private string _walDirectoryDisplay = IpcConstants.DefaultRollbackDirectory;
    private string _recoveryPackStatus = "Henüz kurtarma paketi oluşturulmadı.";

    public ObservableCollection<RollbackTransactionViewModel> Transactions { get; } = new();

    public string WalDirectoryDisplay
    {
        get => _walDirectoryDisplay;
        set => SetProperty(ref _walDirectoryDisplay, value);
    }

    public string RecoveryPackStatus
    {
        get => _recoveryPackStatus;
        set => SetProperty(ref _recoveryPackStatus, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand RollbackAllCommand { get; }
    public ICommand GenerateWinRePackCommand { get; }

    public RollbackViewModel(BrokerIpcClient brokerClient, Action<string> setStatus)
    {
        _brokerClient = brokerClient;
        _setStatus = setStatus;

        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        RollbackAllCommand = new AsyncRelayCommand(RollbackAllAsync);
        GenerateWinRePackCommand = new RelayCommand(GenerateWinRePack);
    }

    public async Task RefreshAsync()
    {
        var txs = await _brokerClient.ListRollbackTransactionsAsync();
        Transactions.Clear();
        foreach (var tx in txs.OrderByDescending(t => t.CreatedAtUtc))
        {
            Transactions.Add(new RollbackTransactionViewModel(tx, RollbackSingleAsync));
        }
    }

    private async Task RollbackSingleAsync(RollbackTransactionViewModel item)
    {
        try
        {
            var result = await _brokerClient.RollbackTransactionAsync(item.TransactionId);
            _setStatus($"İşlem '{item.Title}' geri alındı (Durum: {result.State}).");
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _setStatus($"Geri alma başarısız: {ex.Message}");
        }
    }

    private async Task RollbackAllAsync()
    {
        var active = Transactions.Where(t => t.CanRollback).ToList();
        if (active.Count == 0)
        {
            _setStatus("Geri alınacak aktif WAL işlemi bulunmuyor.");
            return;
        }

        int rolledBack = 0;
        foreach (var tx in active)
        {
            try
            {
                await _brokerClient.RollbackTransactionAsync(tx.TransactionId);
                rolledBack++;
            }
            catch (Exception ex)
            {
                _setStatus($"'{tx.TransactionId}' geri alınırken hata: {ex.Message}");
                break;
            }
        }

        if (rolledBack > 0)
        {
            _setStatus($"{rolledBack} WAL işlemi başarıyla geri alındı.");
            await RefreshAsync();
        }
    }

    private void GenerateWinRePack()
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string baseDir = string.IsNullOrWhiteSpace(desktop) ? AppContext.BaseDirectory : desktop;
            string outDir = Path.Combine(baseDir, $"LatencyForge_WinRE_Recovery_{DateTime.Now:yyyyMMdd_HHmmss}");

            var txModels = Transactions.Select(t => t.Transaction).ToList();
            string createdDir = TrayService.GenerateWinReRecoveryPack(txModels, outDir);
            RecoveryPackStatus = $"Kurtarma paketi oluşturuldu: {createdDir}";
            _setStatus($"Güvenli Mod / WinRE Kurtarma Paketi hazır: {createdDir}");
        }
        catch (Exception ex)
        {
            _setStatus($"Kurtarma paketi oluşturulamadı: {ex.Message}");
        }
    }
}
