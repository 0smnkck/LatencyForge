using LatencyForge.Core.Models;

namespace LatencyForge.Core.Diagnostics;

/// <summary>
/// Input descriptor for auditing an installed Windows driver's age and vendor lineage.
/// </summary>
public sealed record DriverAuditInput(
    string DeviceName,
    string DeviceClass,
    string DriverName,
    string DriverVersion,
    DateTimeOffset? DriverDateUtc,
    string? ProviderName = null,
    string? SystemManufacturer = null);

/// <summary>
/// Result of checking for a significant driver age/generation gap between an integrated GPU (iGPU)
/// and a discrete GPU (dGPU) on hybrid graphics systems.
/// </summary>
public sealed record HybridGpuGapReport(
    bool HasSignificantGap,
    string? IntegratedGpuName,
    DateTimeOffset? IntegratedGpuDriverDateUtc,
    string? DiscreteGpuName,
    DateTimeOffset? DiscreteGpuDriverDateUtc,
    int? AgeGapDays,
    string Summary,
    string? OfficialUpdateUrl);

/// <summary>
/// Evaluates driver age (flagging critical drivers &gt;= 24 months old), detects hybrid GPU driver
/// version/date gaps, and supplies strictly official vendor or OEM support URLs.
/// </summary>
public static class DriverAuditRules
{
    public const int CriticalOutdatedThresholdMonths = 24;
    public const int CriticalOutdatedThresholdDays = 730;
    public const int HybridGpuGapThresholdDays = 540; // ~18 months

    public const string AmdOfficialDriversUrl = "https://www.amd.com/en/support/download/drivers.html";
    public const string IntelOfficialDriversUrl = "https://www.intel.com/content/www/us/en/download-center/home.html";
    public const string NvidiaOfficialDriversUrl = "https://www.nvidia.com/en-us/drivers/";
    public const string RealtekOfficialDownloadsUrl = "https://www.realtek.com/Download/Index?cate_id=193";
    public const string AsusOfficialSupportUrl = "https://www.asus.com/support/download-center/";
    public const string LenovoOfficialSupportUrl = "https://pcsupport.lenovo.com/";
    public const string MsiOfficialSupportUrl = "https://www.msi.com/support/download";
    public const string GigabyteOfficialSupportUrl = "https://www.gigabyte.com/Support";
    public const string DellOfficialSupportUrl = "https://www.dell.com/support/home/";
    public const string HpOfficialSupportUrl = "https://support.hp.com/drivers";
    public const string MicrosoftCatalogUrl = "https://www.catalog.update.microsoft.com/";

    private static readonly HashSet<string> AllowedOfficialHostsSet = new(StringComparer.OrdinalIgnoreCase)
    {
        new Uri(AmdOfficialDriversUrl).IdnHost,
        new Uri(IntelOfficialDriversUrl).IdnHost,
        new Uri(NvidiaOfficialDriversUrl).IdnHost,
        new Uri(RealtekOfficialDownloadsUrl).IdnHost,
        new Uri(AsusOfficialSupportUrl).IdnHost,
        new Uri(LenovoOfficialSupportUrl).IdnHost,
        new Uri(MsiOfficialSupportUrl).IdnHost,
        new Uri(GigabyteOfficialSupportUrl).IdnHost,
        new Uri(DellOfficialSupportUrl).IdnHost,
        new Uri(HpOfficialSupportUrl).IdnHost,
        new Uri(MicrosoftCatalogUrl).IdnHost
    };

    public static IReadOnlySet<string> AllowedOfficialHosts => AllowedOfficialHostsSet;

    /// <summary>
    /// Validates that a URL uses HTTPS, has no userinfo, uses the default port, and matches an exact allowlisted official vendor/OEM host.
    /// </summary>
    public static bool TryValidateOfficialSupportUrl(string? url, out Uri? validatedUri)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort ||
            !AllowedOfficialHostsSet.Contains(uri.IdnHost))
        {
            return false;
        }

        validatedUri = uri;
        return true;
    }

    public static DriverAgeReport EvaluateDriver(DriverAuditInput input, DateTimeOffset? referenceUtc = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        DateTimeOffset now = referenceUtc ?? DateTimeOffset.UtcNow;
        int? ageDays = input.DriverDateUtc.HasValue
            ? Math.Max(0, (int)Math.Floor((now - input.DriverDateUtc.Value).TotalDays))
            : null;

        bool isCriticalCategory = IsCriticalDriverCategory(input);
        bool isOutdated = ageDays.HasValue && isCriticalCategory && ageDays.Value >= CriticalOutdatedThresholdDays;

        string supportUrl = GetOfficialSupportUrl(
            input.DeviceName,
            input.DriverName,
            input.ProviderName,
            input.SystemManufacturer);

        string recommendation;
        if (!ageDays.HasValue)
        {
            recommendation = $"Sürücü tarihi okunamadı. Resmi destek sayfasından ({supportUrl}) sürüm güncelliğini manuel doğrulayın.";
        }
        else if (isOutdated)
        {
            int ageMonths = ageDays.Value / 30;
            recommendation =
                $"Kritik sürücü yaklaşık {ageMonths} aylık ({ageDays.Value} gün >= {CriticalOutdatedThresholdMonths} ay eşiği). " +
                $"Üçüncü parti sürücü güncelleyici kullanmadan yalnızca resmi üretici/OEM sayfasından güncelleyin: {supportUrl}";
        }
        else if (ageDays.Value >= CriticalOutdatedThresholdDays)
        {
            recommendation = $"Sürücü eski ({ageDays.Value} gün); kararlılık veya gecikme sorunu yaşıyorsanız resmi kaynaktan kontrol edin: {supportUrl}";
        }
        else
        {
            recommendation = $"Sürücü güncel aralıkta ({ageDays.Value} gün). Resmi kaynak: {supportUrl}";
        }

        return new DriverAgeReport(
            DeviceName: input.DeviceName,
            DeviceClass: input.DeviceClass,
            DriverName: input.DriverName,
            DriverVersion: input.DriverVersion,
            DriverDateUtc: input.DriverDateUtc,
            AgeDays: ageDays,
            IsOutdated: isOutdated,
            Recommendation: recommendation);
    }

    public static IReadOnlyList<DriverAgeReport> EvaluateAll(
        IEnumerable<DriverAuditInput> inputs,
        DateTimeOffset? referenceUtc = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        DateTimeOffset now = referenceUtc ?? DateTimeOffset.UtcNow;

        return inputs
            .Select(i => EvaluateDriver(i, now))
            .OrderByDescending(static r => r.IsOutdated)
            .ThenByDescending(static r => r.AgeDays ?? -1)
            .ThenBy(static r => r.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static HybridGpuGapReport DetectHybridGpuGap(IEnumerable<DriverAuditInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        List<DriverAuditInput> displayDrivers = inputs
            .Where(static d => IsDisplayDriver(d) && d.DriverDateUtc.HasValue)
            .ToList();

        if (displayDrivers.Count < 2)
        {
            return new HybridGpuGapReport(
                HasSignificantGap: false,
                IntegratedGpuName: null,
                IntegratedGpuDriverDateUtc: null,
                DiscreteGpuName: null,
                DiscreteGpuDriverDateUtc: null,
                AgeGapDays: null,
                Summary: "Hibrit GPU (iGPU + dGPU) sürücü tarih farkı tespit edilmedi.",
                OfficialUpdateUrl: null);
        }

        DriverAuditInput? igpu = displayDrivers.FirstOrDefault(IsLikelyIntegratedGpu);
        DriverAuditInput? dgpu = displayDrivers.FirstOrDefault(d => d != igpu && IsLikelyDiscreteGpu(d));

        if (igpu is null || dgpu is null || !igpu.DriverDateUtc.HasValue || !dgpu.DriverDateUtc.HasValue)
        {
            return new HybridGpuGapReport(
                HasSignificantGap: false,
                IntegratedGpuName: igpu?.DeviceName,
                IntegratedGpuDriverDateUtc: igpu?.DriverDateUtc,
                DiscreteGpuName: dgpu?.DeviceName,
                DiscreteGpuDriverDateUtc: dgpu?.DriverDateUtc,
                AgeGapDays: null,
                Summary: "Birden fazla görüntü bağdaştırıcısı bulundu ancak iGPU/dGPU sürücü tarih farkı kritik değil.",
                OfficialUpdateUrl: null);
        }

        int gapDays = (int)Math.Abs((dgpu.DriverDateUtc.Value - igpu.DriverDateUtc.Value).TotalDays);
        if (gapDays < HybridGpuGapThresholdDays)
        {
            return new HybridGpuGapReport(
                HasSignificantGap: false,
                IntegratedGpuName: igpu.DeviceName,
                IntegratedGpuDriverDateUtc: igpu.DriverDateUtc,
                DiscreteGpuName: dgpu.DeviceName,
                DiscreteGpuDriverDateUtc: dgpu.DriverDateUtc,
                AgeGapDays: gapDays,
                Summary: $"Hibrit GPU sürücü tarih farkı kabul edilebilir aralıkta ({gapDays} gün).",
                OfficialUpdateUrl: null);
        }

        DriverAuditInput olderGpu = igpu.DriverDateUtc.Value <= dgpu.DriverDateUtc.Value ? igpu : dgpu;
        string updateUrl = GetOfficialSupportUrl(
            olderGpu.DeviceName,
            olderGpu.DriverName,
            olderGpu.ProviderName,
            olderGpu.SystemManufacturer);

        string summary =
            $"Hibrit GPU sürücü nesil farkı tespit edildi: {igpu.DeviceName} ({igpu.DriverDateUtc.Value:yyyy-MM-dd}) ile " +
            $"{dgpu.DeviceName} ({dgpu.DriverDateUtc.Value:yyyy-MM-dd}) arasında {gapDays} gün fark var. " +
            $"DXGI/Optimus/MUX sunum hattında mikro takılma ve yüksek DPC riskini azaltmak için eski sürücüyü ({olderGpu.DeviceName}) resmi kaynaktan güncelleyin: {updateUrl}";

        return new HybridGpuGapReport(
            HasSignificantGap: true,
            IntegratedGpuName: igpu.DeviceName,
            IntegratedGpuDriverDateUtc: igpu.DriverDateUtc,
            DiscreteGpuName: dgpu.DeviceName,
            DiscreteGpuDriverDateUtc: dgpu.DriverDateUtc,
            AgeGapDays: gapDays,
            Summary: summary,
            OfficialUpdateUrl: updateUrl);
    }

    /// <summary>
    /// Resolves strictly official vendor or OEM driver support URLs. Never returns third-party driver updater sites.
    /// </summary>
    public static string GetOfficialSupportUrl(
        string? deviceName,
        string? driverName,
        string? providerName = null,
        string? systemManufacturer = null)
    {
        string combined = $"{deviceName} {driverName} {providerName}".Trim();

        if (ContainsAny(combined, "nvidia", "nvlddmkm", "geforce", "rtx", "gtx", "quadro"))
        {
            return NvidiaOfficialDriversUrl;
        }

        if (ContainsAny(combined, "amd", "radeon", "amdkmdag", "amdfendr", "ryzen", "ati"))
        {
            return AmdOfficialDriversUrl;
        }

        if (ContainsAny(combined, "intel", "netwtw", "igdkmd", "xe", "arc", "ax200", "ax201", "ax210", "ax211", "be200", "ibtusb"))
        {
            return IntelOfficialDriversUrl;
        }

        if (ContainsAny(combined, "realtek", "rtk", "rtvhd", "rt640"))
        {
            string? oemUrl = TryGetOemSupportUrl(systemManufacturer);
            return oemUrl ?? RealtekOfficialDownloadsUrl;
        }

        return TryGetOemSupportUrl(systemManufacturer) ?? MicrosoftCatalogUrl;
    }

    public static string? TryGetOemSupportUrl(string? systemManufacturer)
    {
        if (string.IsNullOrWhiteSpace(systemManufacturer))
        {
            return null;
        }

        if (systemManufacturer.Contains("ASUS", StringComparison.OrdinalIgnoreCase)
            || systemManufacturer.Contains("ASUSTeK", StringComparison.OrdinalIgnoreCase)
            || systemManufacturer.Contains("ROG", StringComparison.OrdinalIgnoreCase))
        {
            return AsusOfficialSupportUrl;
        }

        if (systemManufacturer.Contains("Lenovo", StringComparison.OrdinalIgnoreCase))
        {
            return LenovoOfficialSupportUrl;
        }

        if (systemManufacturer.Contains("MSI", StringComparison.OrdinalIgnoreCase)
            || systemManufacturer.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase))
        {
            return MsiOfficialSupportUrl;
        }

        if (systemManufacturer.Contains("Gigabyte", StringComparison.OrdinalIgnoreCase))
        {
            return GigabyteOfficialSupportUrl;
        }

        if (systemManufacturer.Contains("Dell", StringComparison.OrdinalIgnoreCase)
            || systemManufacturer.Contains("Alienware", StringComparison.OrdinalIgnoreCase))
        {
            return DellOfficialSupportUrl;
        }

        if (systemManufacturer.Contains("HP", StringComparison.OrdinalIgnoreCase)
            || systemManufacturer.Contains("Hewlett", StringComparison.OrdinalIgnoreCase))
        {
            return HpOfficialSupportUrl;
        }

        return null;
    }

    private static bool IsCriticalDriverCategory(DriverAuditInput input)
    {
        string combined = $"{input.DeviceClass} {input.DeviceName} {input.DriverName} {input.ProviderName}";

        return ContainsAny(
            combined,
            "Display", "GPU", "NVIDIA", "nvlddmkm", "AMD", "Radeon", "amdkmdag", "Chipset", "PSP", "GPIO",
            "Net", "Wi-Fi", "WiFi", "Wireless", "Netwtw", "Bluetooth", "BTHUSB", "ibtusb",
            "MEDIA", "Audio", "Realtek", "rtk", "HDAudio", "stornvme", "NVMe");
    }

    private static bool IsDisplayDriver(DriverAuditInput input) =>
        input.DeviceClass.Equals("Display", StringComparison.OrdinalIgnoreCase)
        || ContainsAny($"{input.DeviceName} {input.DriverName}", "nvlddmkm", "amdkmdag", "igdkmd", "GeForce", "Radeon", "Intel(R) UHD", "Intel(R) Iris", "Intel(R) Arc");

    private static bool IsLikelyIntegratedGpu(DriverAuditInput input)
    {
        string text = $"{input.DeviceName} {input.DriverName}";
        if (ContainsAny(text, "Intel(R) UHD", "Intel(R) Iris", "Intel(R) HD", "igdkmd"))
        {
            return true;
        }

        if (ContainsAny(text, "AMD Radeon(TM) Graphics", "Radeon Vega", "Radeon 680M", "Radeon 780M", "Radeon 610M", "Radeon(TM) 610M"))
        {
            return true;
        }

        return text.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            && !ContainsAny(text, "RX ", "PRO W", "FirePro");
    }

    private static bool IsLikelyDiscreteGpu(DriverAuditInput input)
    {
        string text = $"{input.DeviceName} {input.DriverName}";
        return ContainsAny(text, "NVIDIA", "GeForce", "RTX", "GTX", "nvlddmkm", "Radeon RX", "Arc A", "Arc B");
    }

    private static bool ContainsAny(string source, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (source.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
