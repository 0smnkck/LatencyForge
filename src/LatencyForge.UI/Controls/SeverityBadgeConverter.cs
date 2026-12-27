using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using LatencyForge.Core.Models;

namespace LatencyForge.UI.Controls;

public sealed class FindingSeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush CriticalBrush = CreateFrozen("#EF4444");
    private static readonly SolidColorBrush HighBrush = CreateFrozen("#F97316");
    private static readonly SolidColorBrush MediumBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush LowBrush = CreateFrozen("#4F8CFF");
    private static readonly SolidColorBrush InfoBrush = CreateFrozen("#64748B");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is FindingSeverity severity)
        {
            return severity switch
            {
                FindingSeverity.Critical => CriticalBrush,
                FindingSeverity.High => HighBrush,
                FindingSeverity.Medium => MediumBrush,
                FindingSeverity.Low => LowBrush,
                _ => InfoBrush
            };
        }

        return InfoBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class FindingSeverityToTurkishConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is FindingSeverity severity)
        {
            return severity switch
            {
                FindingSeverity.Critical => "KRİTİK",
                FindingSeverity.High => "YÜKSEK",
                FindingSeverity.Medium => "ORTA",
                FindingSeverity.Low => "DÜŞÜK",
                _ => "BİLGİ"
            };
        }

        return "BİLGİ";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class RollbackStateToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PreparedBrush = CreateFrozen("#64748B");
    private static readonly SolidColorBrush AppliedBrush = CreateFrozen("#4F8CFF");
    private static readonly SolidColorBrush PendingRebootBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush VerifiedBrush = CreateFrozen("#22C55E");
    private static readonly SolidColorBrush CommittedBrush = CreateFrozen("#16A34A");
    private static readonly SolidColorBrush RolledBackBrush = CreateFrozen("#EF4444");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is RollbackState state)
        {
            return state switch
            {
                RollbackState.Prepared => PreparedBrush,
                RollbackState.Applied => AppliedBrush,
                RollbackState.PendingReboot => PendingRebootBrush,
                RollbackState.Verified => VerifiedBrush,
                RollbackState.Committed => CommittedBrush,
                RollbackState.RolledBack => RolledBackBrush,
                _ => PreparedBrush
            };
        }

        return PreparedBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class RollbackStateToTurkishConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is RollbackState state)
        {
            return state switch
            {
                RollbackState.Prepared => "Hazırlandı (Prepared)",
                RollbackState.Applied => "Uygulandı (Applied)",
                RollbackState.PendingReboot => "Yeniden Başlatma Gerekli",
                RollbackState.Verified => "Doğrulandı (Verified)",
                RollbackState.Committed => "Onaylandı (Committed)",
                RollbackState.RolledBack => "Geri Alındı (RolledBack)",
                _ => state.ToString()
            };
        }

        return string.Empty;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToStatusBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush HealthyBrush = CreateFrozen("#22C55E");
    private static readonly SolidColorBrush WarningBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush CriticalBrush = CreateFrozen("#EF4444");

    public bool UseWarningForFalse { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (flag)
        {
            return HealthyBrush;
        }

        return UseWarningForFalse ? WarningBrush : CriticalBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class DpcIntensityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush IdleBrush = CreateFrozen("#1E222B");
    private static readonly SolidColorBrush LowBrush = CreateFrozen("#163826");
    private static readonly SolidColorBrush WarnBrush = CreateFrozen("#4A3410");
    private static readonly SolidColorBrush CritBrush = CreateFrozen("#4C1D24");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double us = value is double d ? d : 0;
        if (us >= 1000.0)
        {
            return CritBrush;
        }

        if (us >= 350.0)
        {
            return WarnBrush;
        }

        if (us > 10.0)
        {
            return LowBrush;
        }

        return IdleBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

public sealed class DpcIntensityToBorderBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush IdleBrush = CreateFrozen("#2A3040");
    private static readonly SolidColorBrush LowBrush = CreateFrozen("#22C55E");
    private static readonly SolidColorBrush WarnBrush = CreateFrozen("#F59E0B");
    private static readonly SolidColorBrush CritBrush = CreateFrozen("#EF4444");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double us = value is double d ? d : 0;
        if (us >= 1000.0)
        {
            return CritBrush;
        }

        if (us >= 350.0)
        {
            return WarnBrush;
        }

        if (us > 10.0)
        {
            return LowBrush;
        }

        return IdleBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
