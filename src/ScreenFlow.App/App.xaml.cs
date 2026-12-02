using System.IO;
using System.Threading;
using System.Windows;
using ScreenFlow.App.UI;

namespace ScreenFlow.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\ScreenFlow_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\ScreenFlow_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitHandle;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch { }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is MainWindow mw)
                        mw.RestoreFromTray();
                });
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);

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

    protected override void OnExit(ExitEventArgs e)
    {
        _activateWaitHandle?.Unregister(null);
        _activateWaitHandle = null;
        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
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
