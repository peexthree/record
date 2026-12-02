using System.Drawing;
using System.Windows.Forms;
using ScreenFlow.App.Interop;

namespace ScreenFlow.App.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _startStopItem;
    private readonly ToolStripMenuItem _pauseResumeItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly string _versionTag;
    private nint _hIcon;

    public event Action? ShowWindowRequested;
    public event Action? StartStopRequested;
    public event Action? PauseResumeRequested;
    public event Action? ScreenshotRequested;
    public event Action? CheckUpdatesRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        var v = UpdateService.CurrentVersion;
        _versionTag = $"v{v.Major}.{v.Minor}.{v.Build}";

        _startStopItem = new ToolStripMenuItem("Начать запись", null, (_, _) => StartStopRequested?.Invoke());
        _pauseResumeItem = new ToolStripMenuItem("Пауза", null, (_, _) => PauseResumeRequested?.Invoke())
        {
            Enabled = false
        };
        _updateItem = new ToolStripMenuItem("Проверить обновления", null, (_, _) => CheckUpdatesRequested?.Invoke());

        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem($"Открыть ScreenFlow ({_versionTag})", null, (_, _) => ShowWindowRequested?.Invoke()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_startStopItem);
        menu.Items.Add(_pauseResumeItem);
        menu.Items.Add(new ToolStripMenuItem("Скриншот", null, (_, _) => ScreenshotRequested?.Invoke()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitRequested?.Invoke()));

        _notifyIcon = new NotifyIcon
        {
            Icon = CreateAppIcon(),
            Text = $"ScreenFlow {_versionTag} — Запись экрана",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => ShowWindowRequested?.Invoke();
    }

    public void UpdateRecordingState(bool isRecording, bool isPaused)
    {
        _startStopItem.Text = isRecording ? "Остановить запись" : "Начать запись";
        _pauseResumeItem.Enabled = isRecording;
        _pauseResumeItem.Text = isPaused ? "Продолжить" : "Пауза";
        _notifyIcon.Text = isRecording
            ? (isPaused ? $"ScreenFlow {_versionTag} — Пауза" : $"ScreenFlow {_versionTag} — Идет запись...")
            : $"ScreenFlow {_versionTag} — Запись экрана";
    }

    public void SetUpdateAvailable(string tagName)
    {
        _updateItem.Text = $"⬇ Обновить до {tagName}";
    }

    public void SetUpdateEnabled(bool enabled)
    {
        _updateItem.Enabled = enabled;
    }

    public void ShowBalloon(string title, string message)
    {
        _notifyIcon.ShowBalloonTip(2500, title, message, ToolTipIcon.Info);
    }

    private Icon CreateAppIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo != null)
            {
                using var s = streamInfo.Stream;
                return new Icon(s);
            }
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var bgBrush = new SolidBrush(Color.FromArgb(30, 41, 59));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);
        using var recBrush = new SolidBrush(Color.FromArgb(239, 68, 68));
        g.FillEllipse(recBrush, 8, 8, 16, 16);
        _hIcon = bmp.GetHicon();
        return Icon.FromHandle(_hIcon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        if (_hIcon != nint.Zero)
        {
            NativeMethods.DestroyIcon(_hIcon);
            _hIcon = nint.Zero;
        }
    }
}
