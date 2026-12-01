using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services.Encoding;

namespace ScreenFlow.App.UI;

public partial class PostRecordingWindow : Window
{
    private RecordingResult _result;
    private readonly string? _ffmpegPath;
    private readonly DispatcherTimer _seekTimer;
    private CancellationTokenSource? _exportCts;
    private bool _isPlaying;
    private bool _isDraggingSeek;
    private bool _isMuted;

    public PostRecordingWindow(RecordingResult result)
    {
        InitializeComponent();
        _result = result;
        _ffmpegPath = EncoderDetector.FindFfmpegPath();

        _seekTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _seekTimer.Tick += (_, _) =>
        {
            if (!_isDraggingSeek && PreviewPlayer.NaturalDuration.HasTimeSpan)
            {
                SliderSeek.Value = PreviewPlayer.Position.TotalSeconds;
                UpdateSeekLabel();
            }
        };

        RefreshMetadata();

        double totalSec = Math.Max(1.0, result.Duration.TotalSeconds);
        SliderTrimStart.Maximum = totalSec;
        SliderTrimStart.Value = 0;
        SliderTrimEnd.Maximum = totalSec;
        SliderTrimEnd.Value = totalSec;
        SliderSeek.Maximum = totalSec;
        UpdateTrimLabel();
        UpdateSeekLabel();

        PreviewPlayer.MediaOpened += OnMediaOpened;
        PreviewPlayer.MediaFailed += OnMediaFailed;
        PreviewPlayer.MediaEnded += (_, _) =>
        {
            PreviewPlayer.Position = TimeSpan.Zero;
            PreviewPlayer.Pause();
            _isPlaying = false;
            _seekTimer.Stop();
            BtnPlayPause.Content = "▶ Воспроизвести";
            SliderSeek.Value = 0;
            UpdateSeekLabel();
        };

        Loaded += (_, _) => LoadMediaPreview();
        Closed += (_, _) =>
        {
            _seekTimer.Stop();
            _exportCts?.Cancel();
            PreviewPlayer.Stop();
            PreviewPlayer.Source = null;
        };
    }

    private void LoadMediaPreview()
    {
        FallbackThumbnail.Visibility = Visibility.Collapsed;
        FallbackNotice.Visibility = Visibility.Collapsed;

        if (!File.Exists(_result.OutputPath))
        {
            ShowFallback("Файл записи не найден на диске");
            return;
        }

        if (_result.OutputPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            SetEditingButtonsEnabled(false);
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(_result.OutputPath);
                bmp.EndInit();
                FallbackThumbnail.Source = bmp;
                FallbackThumbnail.Visibility = Visibility.Visible;
            }
            catch
            {
                ShowFallback("GIF сохранен на диск");
            }
            return;
        }

        SetEditingButtonsEnabled(true);
        PreviewPlayer.Source = new Uri(_result.OutputPath);
        // Start playback immediately so MediaElement renders frames instead of staying black
        PreviewPlayer.Play();
        _isPlaying = true;
        _seekTimer.Start();
        BtnPlayPause.Content = "⏸ Пауза";
    }

    private void OnMediaOpened(object? sender, RoutedEventArgs e)
    {
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
        {
            double sec = Math.Max(1.0, PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds);
            SliderSeek.Maximum = sec;
            SliderTrimStart.Maximum = sec;
            SliderTrimEnd.Maximum = sec;
            SliderTrimEnd.Value = sec;
            UpdateTrimLabel();
            UpdateSeekLabel();
        }
    }

    private async void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _isPlaying = false;
        _seekTimer.Stop();
        BtnPlayPause.IsEnabled = false;
        SliderSeek.IsEnabled = false;

        if (_ffmpegPath != null && File.Exists(_result.OutputPath))
        {
            string thumb = Path.Combine(Path.GetTempPath(), $"sf_thumb_{Guid.NewGuid():N}.jpg");
            bool ok = await FfmpegRecordingSession.ExtractThumbnailAsync(_ffmpegPath, _result.OutputPath, thumb);
            if (ok && File.Exists(thumb))
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(thumb);
                    bmp.EndInit();
                    FallbackThumbnail.Source = bmp;
                    FallbackThumbnail.Visibility = Visibility.Visible;
                }
                catch { }
                try { File.Delete(thumb); } catch { }
            }
        }

        ShowFallback("Формат не поддерживается встроенным плеером Windows");
    }

    private void ShowFallback(string message)
    {
        FallbackNoticeText.Text = message;
        FallbackNotice.Visibility = Visibility.Visible;
        BtnPlayPause.IsEnabled = false;
    }

    private void SetEditingButtonsEnabled(bool enabled)
    {
        BtnPlayPause.IsEnabled = enabled;
        BtnTrim.IsEnabled = enabled;
        BtnCutMiddle.IsEnabled = enabled;
        BtnAutoZoom.IsEnabled = enabled && (_result.ClickEvents?.Count > 0);
        BtnExport9x16.IsEnabled = enabled;
        BtnExportGif.IsEnabled = enabled;
        BtnExtractMp3.IsEnabled = enabled;
        BtnCompress10.IsEnabled = enabled;
        BtnCompress25.IsEnabled = enabled;
        SliderSeek.IsEnabled = enabled;
    }

    private void RefreshMetadata()
    {
        FileNameText.Text = Path.GetFileName(_result.OutputPath);
        long bytes = File.Exists(_result.OutputPath) ? new FileInfo(_result.OutputPath).Length : _result.FileSizeBytes;
        double mb = bytes / (1024.0 * 1024.0);
        DetailsText.Text = $"{_result.Duration:hh\\:mm\\:ss}  •  {mb:F2} МБ  •  {_result.CaptureEngineUsed}  •  {_result.EncoderUsed}";
    }

    private void UpdateSeekLabel()
    {
        var cur = PreviewPlayer.Position;
        var total = PreviewPlayer.NaturalDuration.HasTimeSpan ? PreviewPlayer.NaturalDuration.TimeSpan : _result.Duration;
        SeekTimeText.Text = $"{cur:mm\\:ss} / {total:mm\\:ss}";
    }

    private void OnSeekDragStarted(object sender, System.Windows.Input.MouseButtonEventArgs e) => _isDraggingSeek = true;

    private void OnSeekDragCompleted(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _isDraggingSeek = false;
        PreviewPlayer.Position = TimeSpan.FromSeconds(SliderSeek.Value);
        UpdateSeekLabel();
    }

    private void OnMuteToggleClick(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        PreviewPlayer.IsMuted = _isMuted;
        BtnMutePreview.Content = _isMuted ? "🔇" : "🔊";
    }

    private void OnTrimChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        if (SliderTrimStart.Value >= SliderTrimEnd.Value - 0.5)
        {
            if (sender == SliderTrimStart)
                SliderTrimStart.Value = Math.Max(0, SliderTrimEnd.Value - 0.5);
            else
                SliderTrimEnd.Value = Math.Min(SliderTrimEnd.Maximum, SliderTrimStart.Value + 0.5);
        }
        UpdateTrimLabel();
    }

    private void UpdateTrimLabel()
    {
        var s = TimeSpan.FromSeconds(SliderTrimStart.Value);
        var e = TimeSpan.FromSeconds(SliderTrimEnd.Value);
        TrimRangeText.Text = $"{s:mm\\:ss} — {e:mm\\:ss}";
    }

    private static string GetUniquePath(string dir, string baseName, string suffix, string ext)
    {
        string candidate = Path.Combine(dir, $"{baseName}{suffix}{ext}");
        int idx = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName}{suffix}_{idx}{ext}");
            idx++;
        }
        return candidate;
    }

    private async Task RunExportAsync(System.Windows.Controls.Button triggerBtn, string busyText, string doneText, Func<IProgress<double>, CancellationToken, Task<bool>> work, Action? onSuccess = null)
    {
        if (_ffmpegPath == null || !File.Exists(_result.OutputPath)) return;

        _exportCts?.Cancel();
        _exportCts = new CancellationTokenSource();

        SetEditingButtonsEnabled(false);
        triggerBtn.Content = busyText;
        ExportProgressBar.Value = 0;
        ExportProgressPanel.Visibility = Visibility.Visible;

        var progress = new Progress<double>(p => ExportProgressBar.Value = p);
        bool ok = await work(progress, _exportCts.Token);

        ExportProgressPanel.Visibility = Visibility.Collapsed;
        SetEditingButtonsEnabled(true);

        if (ok)
        {
            triggerBtn.Content = doneText;
            onSuccess?.Invoke();
        }
        else
        {
            triggerBtn.Content = _exportCts.IsCancellationRequested ? "⏹ Отменено" : "❌ Ошибка";
        }
    }

    private void OnCancelExportClick(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private async void OnTrimClick(object sender, RoutedEventArgs e)
    {
        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;
        _seekTimer.Stop();

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string ext = Path.GetExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "_trim", ext);

        var start = TimeSpan.FromSeconds(SliderTrimStart.Value);
        var end = TimeSpan.FromSeconds(SliderTrimEnd.Value);

        await RunExportAsync(
            BtnTrim,
            "⏳ Обрезка...",
            "✅ Обрезано!",
            (prog, ct) => FfmpegRecordingSession.TrimWithoutReencodeAsync(_ffmpegPath!, _result.OutputPath, outPath, start, end, prog, ct),
            () =>
            {
                if (File.Exists(outPath))
                {
                    _result = _result with { OutputPath = outPath, Duration = end - start };
                    RefreshMetadata();
                }
            });

        LoadMediaPreview();
    }

    private async void OnExport9x16Click(object sender, RoutedEventArgs e)
    {
        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "_shorts_9x16", ".mp4");

        await RunExportAsync(
            BtnExport9x16,
            "⏳ Экспорт 9:16...",
            "✅ Shorts сохранен",
            (prog, ct) => FfmpegRecordingSession.ExportVertical9x16Async(_ffmpegPath!, _result.OutputPath, outPath, _result.Duration, prog, ct));
    }

    private async void OnExportGifClick(object sender, RoutedEventArgs e)
    {
        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "", ".gif");

        await RunExportAsync(
            BtnExportGif,
            "⏳ Экспорт GIF...",
            "✅ GIF сохранен",
            (prog, ct) => FfmpegRecordingSession.ExportGifAsync(_ffmpegPath!, _result.OutputPath, outPath, _result.Duration, prog, ct));
    }

    private async void OnCompress10Click(object sender, RoutedEventArgs e)
        => await CompressAsync(BtnCompress10, 10);

    private async void OnCompress25Click(object sender, RoutedEventArgs e)
        => await CompressAsync(BtnCompress25, 25);

    private async void OnCutMiddleClick(object sender, RoutedEventArgs e)
    {
        var start = TimeSpan.FromSeconds(SliderTrimStart.Value);
        var end = TimeSpan.FromSeconds(SliderTrimEnd.Value);
        if (start.TotalSeconds < 0.5 || (_result.Duration - end).TotalSeconds < 0.5)
        {
            System.Windows.MessageBox.Show(
                "Чтобы вырезать середину, сдвиньте ползунки «Начало» и «Конец» внутрь ролика (отступив от краев хотя бы на 0.5 сек).",
                "Вырезать середину — ScreenFlow", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;
        _seekTimer.Stop();

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string ext = Path.GetExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "_cut", ext);

        await RunExportAsync(
            BtnCutMiddle,
            "⏳ Вырезание...",
            "✅ Середина вырезана!",
            (prog, ct) => FfmpegRecordingSession.CutMiddleAsync(_ffmpegPath!, _result.OutputPath, outPath, start, end, _result.Duration, prog, ct),
            () =>
            {
                if (File.Exists(outPath))
                {
                    _result = _result with { OutputPath = outPath, Duration = _result.Duration - (end - start) };
                    RefreshMetadata();
                }
            });

        LoadMediaPreview();
    }

    private async void OnAutoZoomClick(object sender, RoutedEventArgs e)
    {
        if (_result.ClickEvents == null || _result.ClickEvents.Count == 0) return;

        int vw = PreviewPlayer.NaturalVideoWidth > 0 ? PreviewPlayer.NaturalVideoWidth : 1920;
        int vh = PreviewPlayer.NaturalVideoHeight > 0 ? PreviewPlayer.NaturalVideoHeight : 1080;

        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;
        _seekTimer.Stop();

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "_zoom", ".mp4");

        await RunExportAsync(
            BtnAutoZoom,
            "⏳ Рендер Auto-Zoom...",
            "✅ Auto-Zoom готов!",
            (prog, ct) => FfmpegRecordingSession.ApplyAutoZoomAsync(_ffmpegPath!, _result.OutputPath, outPath, vw, vh, _result.Duration, _result.ClickEvents, prog, ct),
            () =>
            {
                if (File.Exists(outPath))
                {
                    _result = _result with { OutputPath = outPath };
                    RefreshMetadata();
                }
            });

        LoadMediaPreview();
    }

    private async void OnExtractMp3Click(object sender, RoutedEventArgs e)
    {
        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, "", ".mp3");

        await RunExportAsync(
            BtnExtractMp3,
            "⏳ Извлечение MP3...",
            "✅ MP3 сохранен",
            (prog, ct) => FfmpegRecordingSession.ExtractAudioMp3Async(_ffmpegPath!, _result.OutputPath, outPath, _result.Duration, prog, ct));
    }

    private async Task CompressAsync(System.Windows.Controls.Button btn, int maxMb)
    {
        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = GetUniquePath(dir, name, $"_{maxMb}MB", ".mp4");

        await RunExportAsync(
            btn,
            $"⏳ Сжатие < {maxMb} МБ...",
            $"✅ Сжато (< {maxMb} МБ)",
            (prog, ct) => FfmpegRecordingSession.CompressToTargetSizeAsync(_ffmpegPath!, _result.OutputPath, outPath, _result.Duration, maxMb, prog, ct));
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
        {
            PreviewPlayer.Pause();
            _isPlaying = false;
            _seekTimer.Stop();
            BtnPlayPause.Content = "▶ Воспроизвести";
        }
        else
        {
            PreviewPlayer.Play();
            _isPlaying = true;
            _seekTimer.Start();
            BtnPlayPause.Content = "⏸ Пауза";
        }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_result.OutputPath))
        {
            Process.Start(new ProcessStartInfo(_result.OutputPath) { UseShellExecute = true });
        }
    }

    private void OnCopyFileClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_result.OutputPath)) return;

        var files = new StringCollection { _result.OutputPath };
        System.Windows.Clipboard.SetFileDropList(files);
        BtnCopyFile.Content = "✅ Скопировано! (Ctrl+V в мессенджер)";
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_result.OutputPath))
        {
            Process.Start("explorer.exe", $"/select,\"{_result.OutputPath}\"");
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_result.OutputPath))
        {
            Close();
            return;
        }

        var res = System.Windows.MessageBox.Show(
            $"Переместить запись «{Path.GetFileName(_result.OutputPath)}» в Корзину?",
            "Удаление записи — ScreenFlow",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;

        _seekTimer.Stop();
        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;

        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                _result.OutputPath,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        catch { }

        Close();
    }
}
