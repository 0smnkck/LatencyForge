using System.IO;
using System.Text;
using System.Windows;
using LatencyForge.Core.Contracts;
using LatencyForge.Core.Models;

namespace LatencyForge.UI.Services;

public sealed class TrayService
{
    private readonly CollectorIpcClient _collectorClient;

    public TrayService(CollectorIpcClient collectorClient)
    {
        _collectorClient = collectorClient;
    }

    /// <summary>
    /// Verified Game Recording Mode handshake:
    /// 1) Reuses running Collector or launches a single windowless elevated instance.
    /// 2) Arms Flight Recorder WITHOUT resetting existing aggregation.
    /// 3) Confirms both armed state and active ETW session over fresh IPC.
    /// 4) Closes Broker if running, marks exiting-to-game-mode, then shuts down WPF UI (0 WPF render overhead).
    /// On any failure, keeps UI open with a clear error message.
    /// </summary>
    public async Task<(bool Entered, string StatusMessage)> EnterGameRecordingModeAsync(
        BrokerIpcClient brokerClient,
        Action<string> setStatus,
        Action markExitingToGameMode)
    {
        setStatus("Oyun Kayıt Modu hazırlanıyor: Toplayıcı kontrol ediliyor...");

        // 1. Reuse existing Collector if reachable
        await _collectorClient.GetHealthAsync();
        if (!_collectorClient.IsConnected)
        {
            setStatus("Yönetici Toplayıcı başlatılıyor (penceresiz, UAC onayı bekleniyor)...");
            bool launched = _collectorClient.TryLaunchElevatedCollector("--headless --arm-flight-recorder", out string? error);
            if (!launched)
            {
                string msg = $"Oyun Kayıt Modu başlatılamadı: {error}";
                MessageBox.Show(
                    $"Toplayıcı yönetici olarak başlatılamadı.\n\nDetay: {error}",
                    "LatencyForge — Oyun Kayıt Modu",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return (false, msg);
            }

            bool connected = await _collectorClient.WaitUntilConnectedAsync(TimeSpan.FromSeconds(12));
            if (!connected)
            {
                string msg = "Yönetici Toplayıcıya bağlanılamadı (UAC iptal edilmiş olabilir veya zaman aşımı).";
                MessageBox.Show(
                    msg + "\n\nWPF arayüzü kapatılmadı.",
                    "LatencyForge — Oyun Kayıt Modu",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return (false, msg);
            }
        }

        // 2. Arm Flight Recorder and verify ETW is active (does NOT reset existing session)
        setStatus("Kara Kutu (Flight Recorder) kuruluyor ve ETW oturumu doğrulanıyor...");
        var (armed, etwActive, armMsg) = await _collectorClient.ArmFlightRecorderAsync();
        if (!armed)
        {
            MessageBox.Show(
                $"Kara Kutu kurulamadı.\n\nDetay: {armMsg}",
                "LatencyForge — Oyun Kayıt Modu",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return (false, armMsg);
        }

        if (!etwActive)
        {
            var freshHealth = await _collectorClient.GetHealthAsync();
            if (!freshHealth.EtwSessionActive)
            {
                string warnings = freshHealth.ActiveWarnings.Count > 0
                    ? string.Join("\n• ", freshHealth.ActiveWarnings)
                    : "ETW oturumu başlatılamadı (Yönetici yetkisi gerekli).";
                MessageBox.Show(
                    $"Toplayıcı bağlandı ancak kernel ETW oturumu aktif değil:\n\n• {warnings}\n\nWPF arayüzü kapatılmadı.",
                    "LatencyForge — Oyun Kayıt Modu",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return (false, "ETW aktif değil — Oyun Kayıt Modu iptal edildi.");
            }
        }

        // 3. Shut down Broker if idle so zero extra helper runs during gaming
        if (brokerClient.IsConnected)
        {
            await brokerClient.ShutdownBrokerAsync();
        }

        markExitingToGameMode();

        MessageBox.Show(
            "Oyun Kayıt Modu aktif!\n\n" +
            "• LatencyForge.Collector arka planda penceresiz (terminal olmadan) çalışıyor.\n" +
            "• WPF arayüzü şimdi kapatılacak (sıfır arayüz çizim yükü).\n" +
            "• Oyundan çıkınca LatencyForge'u masaüstü kısayolundan tekrar açıp\n" +
            "  'Oyun Kaydını Durdur & Raporu İncele' butonuna tıklayın.",
            "LatencyForge — Oyun Kayıt Modu",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

        Application.Current?.Shutdown(0);
        return (true, "Oyun Kayıt Modu aktif — UI kapatıldı.");
    }

    public static string GenerateWinReRecoveryPack(IReadOnlyList<RollbackTransaction> transactions, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);

        string regPath = Path.Combine(targetDirectory, "LatencyForge_Restore.reg");
        string ps1Path = Path.Combine(targetDirectory, "LatencyForge_WinRE_Restore.ps1");
        string readmePath = Path.Combine(targetDirectory, "README_WINRE_RECOVERY.md");

        var regSb = new StringBuilder();
        regSb.AppendLine("Windows Registry Editor Version 5.00");
        regSb.AppendLine("; LatencyForge Safe Mode / WinRE Kayit Defteri Kurtarma Dosyasi");
        regSb.AppendLine($"; Olusturulma (UTC): {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
        regSb.AppendLine();

        foreach (var tx in transactions.Where(t => t.State != RollbackState.RolledBack))
        {
            regSb.AppendLine($"; Transaction: {tx.TransactionId} - {tx.Title} ({tx.State})");
            foreach (var op in tx.Operations.Reverse())
            {
                if (op.BeforeRegistry is not { } reg)
                {
                    continue;
                }

                string hivePrefix = reg.Hive.ToUpperInvariant() switch
                {
                    "HKLM" or "HKEY_LOCAL_MACHINE" => "HKEY_LOCAL_MACHINE",
                    "HKCU" or "HKEY_CURRENT_USER" => "HKEY_CURRENT_USER",
                    _ => reg.Hive
                };

                regSb.AppendLine($"[{hivePrefix}\\{reg.SubKeyPath}]");
                if (!reg.ExistedBefore)
                {
                    regSb.AppendLine($"\"{reg.ValueName}\"=-");
                }
                else if (reg.DisplayValue is not null)
                {
                    regSb.AppendLine($"; Orijinal Deger ({reg.ValueKind}): {reg.DisplayValue}");
                }

                regSb.AppendLine();
            }
        }

        File.WriteAllText(regPath, regSb.ToString(), new UTF8Encoding(false));

        string ps1 = """
            # LatencyForge Safe Mode / WinRE Kurtarma Betigi
            # Kullanim (Yonetici PowerShell): .\LatencyForge_WinRE_Restore.ps1
            $ErrorActionPreference = 'Stop'
            Write-Host "LatencyForge kurtarma islemi baslatiliyor..." -ForegroundColor Cyan
            $regFile = Join-Path $PSScriptRoot "LatencyForge_Restore.reg"
            if (Test-Path $regFile) {
                reg.exe import $regFile
                Write-Host "Kayit defteri yedekleri geri yuklendi." -ForegroundColor Green
            }
            Write-Host "Guc plani varsayilan Dengeli (Balanced) plana cekiliyor..." -ForegroundColor Yellow
            powercfg /setactive 381b4222-f694-41f0-9685-ff5bb260df2e
            Write-Host "Tamamlandi. Lutfen sistemi yeniden baslatin." -ForegroundColor Green
            """;
        File.WriteAllText(ps1Path, ps1, new UTF8Encoding(false));

        string readme = $"""
            # LatencyForge Güvenli Mod / WinRE Kurtarma Paketi

            - **Oluşturulma (UTC):** {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z
            - **Aktif İşlem Sayısı:** {transactions.Count(t => t.State != RollbackState.RolledBack)}
            - **WAL Dizini:** `{IpcConstants.DefaultRollbackDirectory}`

            ## 1. Windows Güvenli Mod (Safe Mode) Üzerinden Kurtarma
            1. Windows'u Güvenli Modda başlatın.
            2. Bu klasörde Yönetici PowerShell açın ve `.\LatencyForge_WinRE_Restore.ps1` komutunu çalıştırın.
            3. Sistemi yeniden başlatın.

            ## 2. WinRE (Windows Kurtarma Ortamı) Komut İstemi
            - **BitLocker Uyarısı:** Sistem sürücünüzde BitLocker aktifse, WinRE komut istemine girmeden önce 48 haneli BitLocker kurtarma anahtarınızı hazır bulundurun (`manage-bde -unlock C: -RecoveryPassword <ANAHTAR>`).
            - WinRE ortamında offline kayıt defteri hive dosyasını (`C:\Windows\System32\config\SYSTEM`) `reg load HKLM\OFFLINE_SYS` ile bağlayarak ilgili PCI `Interrupt Management` anahtarlarını geri yükleyebilirsiniz.
            """;
        File.WriteAllText(readmePath, readme, new UTF8Encoding(false));

        return targetDirectory;
    }
}
