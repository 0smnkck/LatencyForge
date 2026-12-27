using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LatencyForge.UI.ViewModels;

namespace LatencyForge.UI;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool smokeTest = false;
        string? screenshotPath = null;
        int initialTab = 0;

        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i].Equals("--smoke-test", StringComparison.OrdinalIgnoreCase))
            {
                smokeTest = true;
            }
            else if (e.Args[i].Equals("--screenshot", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                screenshotPath = e.Args[++i];
            }
            else if (e.Args[i].Equals("--tab", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length &&
                     int.TryParse(e.Args[++i], out int parsedTab))
            {
                initialTab = parsedTab;
            }
        }

        if (smokeTest)
        {
            RunSmokeTest(screenshotPath, initialTab);
            return;
        }

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private void RunSmokeTest(string? screenshotPath, int initialTab)
    {
        var vm = new MainViewModel();
        vm.PrepareSmokeTestState(initialTab);

        var window = new MainWindow(vm, autoInitialize: false)
        {
            Width = 1280,
            Height = 800,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 20,
            Top = 20,
            ShowInTaskbar = false
        };

        MainWindow = window;

        window.ContentRendered += (_, _) =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(screenshotPath))
                    {
                        SaveWindowScreenshot(window, screenshotPath);
                    }

                    window.Close();
                    Shutdown(0);
                }
                catch
                {
                    Shutdown(1);
                }
            }));
        };

        window.Show();
    }

    private static void SaveWindowScreenshot(Window window, string outputPath)
    {
        window.UpdateLayout();

        var source = PresentationSource.FromVisual(window);
        double dpiX = 96.0 * (source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0);
        double dpiY = 96.0 * (source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0);

        int pixelWidth = Math.Max(1, (int)Math.Round(window.ActualWidth * dpiX / 96.0));
        int pixelHeight = Math.Max(1, (int)Math.Round(window.ActualHeight * dpiY / 96.0));

        var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, dpiX, dpiY, PixelFormats.Pbgra32);
        rtb.Render(window);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }
}
