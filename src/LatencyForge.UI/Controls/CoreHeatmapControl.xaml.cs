using System.Collections;
using System.Windows;
using System.Windows.Controls;

namespace LatencyForge.UI.Controls;

public partial class CoreHeatmapControl : UserControl
{
    public static readonly DependencyProperty CoresProperty = DependencyProperty.Register(
        nameof(Cores),
        typeof(IEnumerable),
        typeof(CoreHeatmapControl),
        new PropertyMetadata(null));

    public IEnumerable? Cores
    {
        get => (IEnumerable?)GetValue(CoresProperty);
        set => SetValue(CoresProperty, value);
    }

    public CoreHeatmapControl()
    {
        InitializeComponent();
    }
}
