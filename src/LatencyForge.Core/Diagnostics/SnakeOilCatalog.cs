using LatencyForge.Core.Models;

namespace LatencyForge.Core.Diagnostics;

/// <summary>
/// Curated catalog of excluded "snake-oil" Windows latency tweaks that LatencyForge deliberately
/// refuses to apply, with concise technical rationales in Turkish.
/// </summary>
public static class SnakeOilCatalog
{
    public static IReadOnlyList<SnakeOilItem> Items { get; } =
    [
        new SnakeOilItem(
            MythId: "SNAKEOIL-STANDBY-PURGE",
            Name: "Standby List Otomatik Temizleme (ISLC / EmptyStandbyList)",
            ClaimedBenefit: "Belleği sürekli boşaltarak oyun içi mikro takılmaları ve girdi gecikmesini azalttığı iddia edilir.",
            RealitySummary: "Windows Standby List zaten ihtiyaç anında anında serbest bırakılan sıcak dosya önbelleğidir. Periyodik temizleme, oyun dokularının ve shader dosyalarının RAM'den atılıp diskten yeniden okunmasına (hard pagefault) yol açarak takılmaları artırır.",
            EvidenceReferences: ["Windows Internals (Memory Management)", "ETW HardPageFault Profiling"],
            RiskIfApplied: "Artan Hard Pagefault sayısı, ek Disk I/O beklemeleri ve belirgin %0.1 düşük FPS düşüşü."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-BCDEDIT-HPET-TICK",
            Name: "bcdedit HPET / useplatformclock / disabledynamictick Zorlama",
            ClaimedBenefit: "Zamanlayıcı hassasiyetini artırarak nişan alma hissini ve kare tutarlılığını iyileştirdiği öne sürülür.",
            RealitySummary: "Modern x64 sistemler sabit hızlı TSC (Invariant TSC) tabanlı QPC kullanır; useplatformclock=true sistemi çok daha yavaş olan HPET/PMTimer okumalarına zorlayarak her zaman damgası çağrısında ek CPU maliyeti oluşturur. disabledynamictick ise yalnızca güç tasarrufunu bozup gereksiz kesme yükü üretir.",
            EvidenceReferences: ["Microsoft Learn: Acquiring high-resolution time stamps", "QPC/TSC Hardware Benchmarks"],
            RiskIfApplied: "Yüksek sistem çağrısı maliyeti, artan DPC/kesme yükü ve bazı oyunlarda FPS düşüşü."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-GLOBAL-05MS-TIMER",
            Name: "Kalıcı Global 0.5 ms Zamanlayıcı Çözünürlüğü Zorlama",
            ClaimedBenefit: "Tüm Windows'ta sürekli 0.5 ms timer resolution zorlamanın gecikmeyi düşürdüğü iddia edilir.",
            RealitySummary: "Windows 10 2004 ve Windows 11 itibarıyla zamanlayıcı çözünürlüğü süreç bazlıdır ve oyunlar ihtiyaç duyduğunda kendi hassasiyetini zaten talep eder. Global zorlama, arka plan süreçlerini gereksiz yere sık uyandırarak CPU önbellek kirliliği ve termal yük oluşturur.",
            EvidenceReferences: ["Windows 11 GlobalTimerResolutionRequests", "Kernel Clock Interrupt Telemetry"],
            RiskIfApplied: "Artan CPU güç tüketimi, daha yüksek sıcaklık ve arka plan gürültüsü kaynaklı uyanma gecikmesi."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-REALTIME-PRIORITY",
            Name: "Oyun veya Sistem Süreçlerine Realtime Öncelik Verme",
            ClaimedBenefit: "Oyun sürecini en yüksek önceliğe alarak kesintisiz maksimum performans sağladığı iddia edilir.",
            RealitySummary: "Realtime öncelik sınıfı, fare/klavye girdi işleyicilerinin, ses alt sisteminin ve kritik çekirdek iş parçacıklarının önüne geçer. Oyun çekirdekleri doyurduğunda sistem girişleri kilitlenir ve beklenmedik kare donmaları yaşanır.",
            EvidenceReferences: ["Microsoft Learn: Scheduling Priorities"],
            RiskIfApplied: "Girdi donmaları, ses kopmaları ve sistemin tamamen yanıtsız kalması."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-DISABLE-PAGEFILE",
            Name: "Sanal Belleği (Pagefile) Tamamen Kapatma",
            ClaimedBenefit: "Disk kullanımını sıfırlayarak tüm verilerin hızlı RAM'de kalmasını sağladığı savunulur.",
            RealitySummary: "Windows sanal bellek yöneticisi, kullanılmayan özel sayfaları diskte yedekleyerek fiziksel RAM'i aktif oyun verileri ve dosya önbelleği için korur. Pagefile kapatıldığında commit limiti daralır ve bellek baskısında uygulamalar aniden çöker.",
            EvidenceReferences: ["Windows Internals (Commit Charge & Paging)"],
            RiskIfApplied: "Out-of-Memory çökmeleri, oyun kapanmaları ve bellek tahsis hataları."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-BLANKET-MSI",
            Name: "Tüm PCI Aygıtlarında Körlemesine MSI Modunu Açma",
            ClaimedBenefit: "Sistemdeki her aygıtta MSI'ı zorla etkinleştirmenin DPC gecikmesini sıfırladığı iddia edilir.",
            RealitySummary: "MSI desteği aygıt donanımına ve sürücü mimarisine bağlıdır; bazı eski veya hatalı sürücüler MSI modunda kesme kaybı, yüksek gecikme veya mavi ekran üretir. MSI yalnızca desteklediği doğrulanan ve yüksek DPC/ISR kanıtı bulunan seçili aygıtlarda uygulanmalıdır.",
            EvidenceReferences: ["PCIe MSI/MSI-X Interrupt Architecture", "Windows Driver Kit (WDK)"],
            RiskIfApplied: "Aygıt kopmaları, BSOD (mavi ekran) ve ses/ağ sürücüsü kararsızlığı."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-BLIND-CPUPARK-SMT-CSTATE",
            Name: "Körlemesine Core Parking / SMT / C-State Kapatma",
            ClaimedBenefit: "Tüm güç tasarrufu ve SMT özelliklerini kapatmanın her sistemde FPS ve gecikmeyi iyileştirdiği söylenir.",
            RealitySummary: "Modern Intel/AMD işlemciler tek çekirdek turbo (Boost) frekansına ulaşmak için boş çekirdeklerin derin C-State uyku durumuna geçmesine ihtiyaç duyar. Körlemesine C-State/SMT kapatmak termal bütçeyi tüketerek turbo frekansını düşürür ve çok iş parçacıklı oyun motorlarını yavaşlatır.",
            EvidenceReferences: ["AMD Precision Boost 2 & Intel Turbo Boost Architecture"],
            RiskIfApplied: "Daha düşük boost saat hızları, yüksek sıcaklık, termal kısıtlama ve çok çekirdekli oyunlarda FPS kaybı."),

        new SnakeOilItem(
            MythId: "SNAKEOIL-DISABLE-DEFENDER-HVCI-DEBLOAT",
            Name: "Windows Defender / VBS-HVCI Kapatma ve Agresif Debloat Betikleri",
            ClaimedBenefit: "Güvenlik özelliklerini ve sistem bileşenlerini silmenin ciddi FPS artışı sağladığı iddia edilir.",
            RealitySummary: "Agresif debloat betikleri Windows Update, Store, oyun anti-cheat sürücüleri ve sistem telemetri bağımlılıklarını bozarak onarılması zor kararlılık sorunları yaratır. Defender veya HVCI'yı kalıcı kapatmak sistemi ciddi güvenlik açıklarına maruz bırakır ve modern anti-cheat yazılımlarıyla uyumsuzluk doğurabilir.",
            EvidenceReferences: ["Microsoft Security Baselines", "Kernel Anti-Cheat Compatibility Requirements"],
            RiskIfApplied: "Bozulan Windows güncellemeleri, anti-cheat engellemeleri ve kritik güvenlik zaafiyeti.")
    ];
}
