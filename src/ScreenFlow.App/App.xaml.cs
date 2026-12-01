using System.IO;
using System.Windows;
using ScreenFlow.App.UI;

namespace ScreenFlow.App;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            System.Windows.MessageBox.Show(
                $"Произошла непредвиденная ошибка:\n{args.Exception.Message}\n\nПодробности сохранены в %LocalAppData%\\ScreenFlow\\logs.",
                "ScreenFlow",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("AppDomainUnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenFlow", "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, $"crash_{DateTime.Now:yyyy-MM-dd}.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] [{source}]\n{ex}\n---\n");
        }
        catch { }
    }
}
