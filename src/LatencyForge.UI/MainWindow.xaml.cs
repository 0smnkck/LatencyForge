using System.ComponentModel;
using System.Windows;
using LatencyForge.UI.ViewModels;

namespace LatencyForge.UI;

public partial class MainWindow : Window
{
    private readonly bool _autoInitialize;
    private bool _shutdownCompleted;
    private bool _isClosingAsync;

    public MainViewModel ViewModel { get; }

    public MainWindow() : this(new MainViewModel(), autoInitialize: true)
    {
    }

    public MainWindow(MainViewModel viewModel, bool autoInitialize)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;
        _autoInitialize = autoInitialize;

        if (autoInitialize)
        {
            Loaded += async (_, _) => await ViewModel.InitializeAsync();
        }

        Closing += OnWindowClosing;
        Closed += (_, _) => ViewModel.Dispose();
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        // Smoke tests and intentional Game Recording Mode exits close immediately.
        if (!_autoInitialize || _shutdownCompleted || ViewModel.IsExitingToGameMode)
        {
            return;
        }

        if (_isClosingAsync)
        {
            e.Cancel = true;
            return;
        }

        if (!ViewModel.HasAnyConnectedHelper)
        {
            return;
        }

        if (ViewModel.HasActiveBackgroundRecording)
        {
            MessageBoxResult choice = MessageBox.Show(
                "Canlı ETW / Oyun Kayıt Modu şu anda arka planda çalışıyor.\n\n" +
                "• EVET: Kayda arka planda devam et (yalnızca arayüz kapanır)\n" +
                "• HAYIR: Toplayıcı ve Broker'ı da güvenli biçimde kapat\n" +
                "• İPTAL: Uygulamada kal",
                "LatencyForge — Kapatma Seçeneği",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                e.Cancel = true;
                _isClosingAsync = true;
                await ViewModel.ShutdownHelpersAsync(keepArmedCollector: true);
                _shutdownCompleted = true;
                Close();
                return;
            }
        }

        e.Cancel = true;
        _isClosingAsync = true;
        await ViewModel.ShutdownHelpersAsync(keepArmedCollector: false);
        _shutdownCompleted = true;
        Close();
    }
}
