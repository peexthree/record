using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services.Encoding;

namespace ScreenFlow.App.UI;

public partial class PostRecordingWindow : Window
{
    private RecordingResult _result;
    private readonly string? _ffmpegPath;
    private bool _isPlaying;

    public PostRecordingWindow(RecordingResult result)
    {
        InitializeComponent();
        _result = result;
        _ffmpegPath = EncoderDetector.FindFfmpegPath();

        RefreshMetadata();

        double totalSec = Math.Max(1.0, result.Duration.TotalSeconds);
        SliderTrimStart.Maximum = totalSec;
        SliderTrimStart.Value = 0;
        SliderTrimEnd.Maximum = totalSec;
        SliderTrimEnd.Value = totalSec;
        UpdateTrimLabel();

        if (File.Exists(result.OutputPath) && !result.OutputPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            PreviewPlayer.Source = new Uri(result.OutputPath);
            PreviewPlayer.MediaEnded += (_, _) =>
            {
                PreviewPlayer.Position = TimeSpan.Zero;
                PreviewPlayer.Pause();
                _isPlaying = false;
                BtnPlayPause.Content = "▶ Воспроизвести";
            };
        }
        else
        {
            BtnPlayPause.IsEnabled = false;
            BtnTrim.IsEnabled = false;
            BtnExport9x16.IsEnabled = false;
            BtnExportGif.IsEnabled = false;
            GifNotice.Visibility = Visibility.Visible;
        }
    }

    private void RefreshMetadata()
    {
        FileNameText.Text = Path.GetFileName(_result.OutputPath);
        long bytes = File.Exists(_result.OutputPath) ? new FileInfo(_result.OutputPath).Length : _result.FileSizeBytes;
        double mb = bytes / (1024.0 * 1024.0);
        DetailsText.Text = $"{_result.Duration:hh\\:mm\\:ss}  •  {mb:F2} МБ  •  {_result.CaptureEngineUsed}  •  {_result.EncoderUsed}";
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

    private async void OnTrimClick(object sender, RoutedEventArgs e)
    {
        if (_ffmpegPath == null || !File.Exists(_result.OutputPath)) return;

        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;
        BtnTrim.IsEnabled = false;
        BtnTrim.Content = "⏳ Обрезка...";

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string ext = Path.GetExtension(_result.OutputPath);
        string outPath = Path.Combine(dir, $"{name}_trim{ext}");

        var start = TimeSpan.FromSeconds(SliderTrimStart.Value);
        var end = TimeSpan.FromSeconds(SliderTrimEnd.Value);

        bool ok = await FfmpegRecordingSession.TrimWithoutReencodeAsync(_ffmpegPath, _result.OutputPath, outPath, start, end);
        if (ok && File.Exists(outPath))
        {
            _result = _result with { OutputPath = outPath, Duration = end - start };
            RefreshMetadata();
            PreviewPlayer.Source = new Uri(outPath);
            BtnTrim.Content = "✅ Обрезано!";
        }
        else
        {
            PreviewPlayer.Source = new Uri(_result.OutputPath);
            BtnTrim.Content = "❌ Ошибка обрезки";
        }
        BtnTrim.IsEnabled = true;
    }

    private async void OnExport9x16Click(object sender, RoutedEventArgs e)
    {
        if (_ffmpegPath == null || !File.Exists(_result.OutputPath)) return;
        BtnExport9x16.IsEnabled = false;
        BtnExport9x16.Content = "⏳ Экспорт 9:16...";

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = Path.Combine(dir, $"{name}_shorts_9x16.mp4");

        bool ok = await FfmpegRecordingSession.ExportVertical9x16Async(_ffmpegPath, _result.OutputPath, outPath);
        BtnExport9x16.Content = ok ? "✅ Shorts сохранен" : "❌ Ошибка";
        BtnExport9x16.IsEnabled = true;
    }

    private async void OnExportGifClick(object sender, RoutedEventArgs e)
    {
        if (_ffmpegPath == null || !File.Exists(_result.OutputPath)) return;
        BtnExportGif.IsEnabled = false;
        BtnExportGif.Content = "⏳ Экспорт GIF...";

        string dir = Path.GetDirectoryName(_result.OutputPath)!;
        string name = Path.GetFileNameWithoutExtension(_result.OutputPath);
        string outPath = Path.Combine(dir, $"{name}.gif");

        bool ok = await FfmpegRecordingSession.ExportGifAsync(_ffmpegPath, _result.OutputPath, outPath);
        BtnExportGif.Content = ok ? "✅ GIF сохранен" : "❌ Ошибка";
        BtnExportGif.IsEnabled = true;
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
        {
            PreviewPlayer.Pause();
            _isPlaying = false;
            BtnPlayPause.Content = "▶ Воспроизвести";
        }
        else
        {
            PreviewPlayer.Play();
            _isPlaying = true;
            BtnPlayPause.Content = "⏸ Пауза";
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
        PreviewPlayer.Stop();
        PreviewPlayer.Source = null;

        try
        {
            if (File.Exists(_result.OutputPath))
                File.Delete(_result.OutputPath);
        }
        catch { }

        Close();
    }
}
