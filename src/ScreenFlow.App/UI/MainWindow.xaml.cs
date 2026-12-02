using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using ScreenFlow.App.Models;
using ScreenFlow.App.Services;
using ScreenFlow.App.Services.Audio;
using ScreenFlow.App.Services.Capture;
using ScreenFlow.App.Services.Encoding;
using ScreenFlow.App.UI.Overlays;
using WinForms = System.Windows.Forms;

namespace ScreenFlow.App.UI;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService = new();
    private readonly AudioMixerService _audioMixer = new();
    private readonly HotkeyService _hotkeyService = new();
    private readonly TrayService _trayService = new();
    private readonly InputMonitorService _inputMonitor = new();
    private readonly DispatcherTimer _uiTimer;

    private string? _ffmpegPath;
    private ICaptureEngine? _captureEngine;
    private FfmpegRecordingSession? _recordingSession;
    private FloatingControlBar? _floatingBar;
    private RecordingBorderOverlay? _borderOverlay;
    private WebcamOverlayWindow? _webcamOverlay;
    private KeystrokeAndClickOverlay? _keystrokeOverlay;
    private AnnotationOverlayWindow? _annotationOverlay;
    private bool _isDrawingActive;
    private UpdateInfo? _pendingUpdate;
    private readonly List<ClickZoomEvent> _recordedClicks = new();
    private CaptureRegion _activeCaptureBounds = new(0, 0, 1920, 1080);

    private bool _isRecording;
    private bool _isPaused;
    private bool _isMicMuted;
    private bool _isExiting;
    private bool _isCheckingUpdates;
    private bool _isInstallingUpdate;

    public MainWindow()
    {
        InitializeComponent();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _uiTimer.Tick += async (_, _) =>
        {
            if (_isRecording && _recordingSession != null)
            {
                _floatingBar?.UpdateTimer(_recordingSession.ActiveDuration);

                int autoStopMin = _settingsService.Current.AutoStopMinutes;
                if (autoStopMin > 0 && _recordingSession.ActiveDuration.TotalMinutes >= autoStopMin)
                {
                    await StopRecordingAsync();
                    _trayService.ShowBalloon("Автоостановка", $"Запись остановлена по таймеру ({autoStopMin} мин).");
                }
            }
        };

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var appVer = UpdateService.CurrentVersion;
        TxtAppVersion.Text = $"v{appVer.Major}.{appVer.Minor}.{appVer.Build}";

        _ffmpegPath = EncoderDetector.FindFfmpegPath();
        if (_ffmpegPath == null)
        {
            FfmpegStatusText.Text = "FFmpeg не найден!";
            FfmpegStatusText.Foreground = System.Windows.Media.Brushes.OrangeRed;
            BtnStartRecord.IsEnabled = false;
        }
        else
        {
            FfmpegStatusText.Text = "FFmpeg готов";
        }

        LoadDevices();
        ApplySettingsToUi();

        _audioMixer.LevelsUpdated += (sysLvl, micLvl) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                VuSystem.Value = sysLvl;
                VuMic.Value = micLvl;
            });
        };
        _audioMixer.MutedMicSpeechDetected += () =>
        {
            Dispatcher.BeginInvoke(() =>
                _trayService.ShowBalloon("Микрофон выключен!", "Похоже, вы говорите, но микрофон на паузе (Mute)."));
        };
        RestartAudioMonitoring();

        var hwnd = new WindowInteropHelper(this).Handle;
        _hotkeyService.Initialize(this);
        _hotkeyService.StartStopPressed += () => Dispatcher.Invoke(ToggleRecording);
        _hotkeyService.PauseResumePressed += () => Dispatcher.Invoke(TogglePause);
        _hotkeyService.ScreenshotPressed += () => Dispatcher.Invoke(TakeScreenshot);
        _hotkeyService.DrawPressed += () => Dispatcher.Invoke(ToggleAnnotationMode);

        var s = _settingsService.Current;
        RegisterHotkeysWithFeedback(s);

        _trayService.ShowWindowRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _trayService.StartStopRequested += () => Dispatcher.Invoke(ToggleRecording);
        _trayService.PauseResumeRequested += () => Dispatcher.Invoke(TogglePause);
        _trayService.ScreenshotRequested += () => Dispatcher.Invoke(TakeScreenshot);
        _trayService.CheckUpdatesRequested += () => Dispatcher.Invoke(() =>
        {
            RestoreFromTray();
            TabBtnSettings.IsChecked = true;
            if (_isInstallingUpdate) return;
            if (_pendingUpdate != null)
                OnInstallUpdateClick(this, new RoutedEventArgs());
            else
                OnCheckUpdatesClick(this, new RoutedEventArgs());
        });
        _trayService.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        string currentVer = UpdateService.CurrentVersion.ToString(3);
        UpdateVersionText.Text = $"Версия: {currentVer}";
        RefreshLibrary();
        _ = LoadWebcamsAsync();
        _ = CheckCrashRecoveryAsync();
        _ = CheckForUpdatesSilentlyAsync();

        if (s.LastSeenVersion != currentVer)
        {
            bool wasPreviousVersion = !string.IsNullOrEmpty(s.LastSeenVersion);
            s.LastSeenVersion = currentVer;
            _settingsService.Save();

            if (wasPreviousVersion)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var win = new ChangelogWindow { Owner = this };
                    win.ShowDialog();
                });
            }
        }
    }

    private void RegisterHotkeysWithFeedback(AppSettings s)
    {
        var conflicts = _hotkeyService.RegisterAll(s.HotkeyStartStop, s.HotkeyPauseResume, s.HotkeyScreenshot, s.HotkeyDraw);
        if (conflicts.Count > 0)
        {
            HotkeyConflictText.Text = "⚠ Заняты другим приложением: " + string.Join(", ", conflicts);
            HotkeyConflictText.Visibility = Visibility.Visible;
        }
        else
        {
            HotkeyConflictText.Visibility = Visibility.Collapsed;
        }
    }

    private async Task LoadWebcamsAsync()
    {
        var cams = await WebcamOverlayWindow.GetWebcamsAsync();
        ComboWebcams.ItemsSource = cams;
        if (cams.Count > 0)
        {
            string? savedId = _settingsService.Current.SelectedWebcamId;
            int idx = !string.IsNullOrEmpty(savedId) ? cams.FindIndex(c => c.Id == savedId) : 0;
            ComboWebcams.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    private async Task CheckCrashRecoveryAsync()
    {
        if (_ffmpegPath == null) return;
        string dir = _settingsService.Current.OutputDirectory;
        if (!Directory.Exists(dir)) return;

        var orphaned = Directory.GetFiles(dir, ".*_temp_*.mkv");
        if (orphaned.Length == 0) return;

        var res = System.Windows.MessageBox.Show(
            $"Найдена незавершенная запись ({orphaned.Length} файл(ов)), оставшаяся после сбоя.\nВосстановить в MP4?",
            "Восстановление записи — ScreenFlow",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (res == MessageBoxResult.Yes)
        {
            foreach (var mkv in orphaned)
            {
                string name = Path.GetFileNameWithoutExtension(mkv).TrimStart('.');
                int idx = name.IndexOf("_temp_", StringComparison.Ordinal);
                if (idx > 0) name = name[..idx];
                string mp4 = Path.Combine(dir, $"{name}_recovered.mp4");
                if (await FfmpegRecordingSession.RecoverMkvToMp4Async(_ffmpegPath, mkv, mp4) && File.Exists(mp4))
                {
                    try { File.Delete(mkv); } catch { }
                }
            }
            RefreshLibrary();
            _trayService.ShowBalloon("Восстановление завершено", "Прерванные записи сохранены в MP4.");
        }
        else if (res == MessageBoxResult.No)
        {
            foreach (var mkv in orphaned)
            {
                try { File.Delete(mkv); } catch { }
            }
        }
    }

    private void ShowUpdateFoundUi(UpdateInfo info)
    {
        _pendingUpdate = info;
        string notes = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "Нажмите «Что нового?», чтобы посмотреть детали, или «Обновить»." : info.ReleaseNotes;
        UpdateBannerTitle.Text = $"Доступно обновление {info.TagName}";
        UpdateBannerNotes.Text = notes;
        if (!_isInstallingUpdate)
        {
            UpdateBannerProgressPanel.Visibility = Visibility.Collapsed;
            UpdateBannerProgress.Value = 0;
        }
        BtnBannerInstallUpdate.IsEnabled = !_isInstallingUpdate;
        BtnInstallUpdate.IsEnabled = !_isInstallingUpdate;
        UpdateBanner.Visibility = Visibility.Visible;

        UpdateStatusText.Text = $"Доступна версия {info.TagName}! Нажмите «Что нового?», чтобы прочитать список изменений без скачивания.";
        UpdateStatusText.Foreground = System.Windows.Media.Brushes.LightSkyBlue;
        BtnViewUpdateNotes.Visibility = Visibility.Visible;
        BtnInstallUpdate.Visibility = Visibility.Visible;
        _trayService.SetUpdateAvailable(info.TagName);
    }

    private async Task CheckForUpdatesSilentlyAsync()
    {
        try
        {
            var info = await UpdateService.CheckForUpdatesAsync();
            if (info != null)
            {
                ShowUpdateFoundUi(info);
                _trayService.ShowBalloon("Доступно обновление", $"ScreenFlow {info.TagName} готов к установке.");
            }
        }
        catch
        {
            // Silent ignore when offline or no releases published yet
        }
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (_isCheckingUpdates || _isInstallingUpdate) return;
        _isCheckingUpdates = true;
        BtnCheckUpdates.IsEnabled = false;
        UpdateStatusText.Text = "Проверка обновлений...";
        try
        {
            var info = await UpdateService.CheckForUpdatesAsync();
            if (info != null)
            {
                ShowUpdateFoundUi(info);
            }
            else
            {
                _pendingUpdate = null;
                UpdateBanner.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = "У вас установлена самая свежая версия.";
                UpdateStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
                BtnViewUpdateNotes.Visibility = Visibility.Collapsed;
                BtnInstallUpdate.Visibility = Visibility.Collapsed;
            }
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            UpdateStatusText.Text = "На GitHub пока нет опубликованных релизов.";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Ошибка проверки обновлений: {ex.Message}";
        }
        finally
        {
            _isCheckingUpdates = false;
            BtnCheckUpdates.IsEnabled = !_isInstallingUpdate;
        }
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null || _isInstallingUpdate) return;
        _isInstallingUpdate = true;
        BtnInstallUpdate.IsEnabled = false;
        BtnBannerInstallUpdate.IsEnabled = false;
        BtnCheckUpdates.IsEnabled = false;
        _trayService.SetUpdateEnabled(false);

        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateStatusText.Text = $"Загрузка ScreenFlow {_pendingUpdate.TagName}...";

        UpdateBannerProgress.Value = 0;
        UpdateBannerProgressText.Text = $"Загрузка ScreenFlow {_pendingUpdate.TagName}...";
        UpdateBannerProgressText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x93, 0xC5, 0xFD));
        UpdateBannerPercentText.Text = "0%";
        UpdateBannerProgressPanel.Visibility = Visibility.Visible;

        try
        {
            var progress = new Progress<double>(p =>
            {
                double clamped = Math.Clamp(p, 0, 1);
                UpdateProgress.Value = clamped;
                UpdateBannerProgress.Value = clamped;
                UpdateBannerPercentText.Text = $"{(int)Math.Round(clamped * 100)}%";
            });
            bool started = await UpdateService.DownloadAndInstallAsync(_pendingUpdate, progress);
            if (started)
            {
                _isExiting = true;
                System.Windows.Application.Current.Shutdown();
                return;
            }
            const string notFoundMsg = "В релизе не найден подходящий файл обновления.";
            UpdateStatusText.Text = notFoundMsg;
            UpdateBannerProgressText.Text = notFoundMsg;
            UpdateBannerProgressText.Foreground = System.Windows.Media.Brushes.Orange;
        }
        catch (Exception ex)
        {
            string errMsg = $"Ошибка загрузки обновления: {ex.Message}";
            UpdateStatusText.Text = errMsg;
            UpdateBannerProgressText.Text = errMsg;
            UpdateBannerProgressText.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        finally
        {
            if (!_isExiting)
            {
                _isInstallingUpdate = false;
                BtnInstallUpdate.IsEnabled = true;
                BtnBannerInstallUpdate.IsEnabled = true;
                BtnCheckUpdates.IsEnabled = !_isCheckingUpdates;
                _trayService.SetUpdateEnabled(true);
            }
        }
    }

    private void OnViewUpdateNotesClick(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        var win = new ChangelogWindow(_pendingUpdate, showUpdateOnly: true) { Owner = this };
        win.ShowDialog();
        if (win.InstallRequested)
        {
            OnInstallUpdateClick(sender, e);
        }
    }

    private void OnOpenChangelogClick(object sender, RoutedEventArgs e)
    {
        var win = new ChangelogWindow(_pendingUpdate) { Owner = this };
        win.ShowDialog();
        if (win.InstallRequested)
        {
            OnInstallUpdateClick(sender, e);
        }
    }

    private void LoadDevices()
    {
        var monitors = DpiHelper.GetMonitors();
        ComboMonitors.ItemsSource = monitors;
        if (monitors.Count > 0) ComboMonitors.SelectedIndex = 0;

        RefreshWindowsList();

        var mics = AudioMixerService.GetMicrophones();
        ComboMics.ItemsSource = mics;
        if (mics.Count > 0)
        {
            int defIdx = mics.FindIndex(m => m.IsDefault);
            ComboMics.SelectedIndex = defIdx >= 0 ? defIdx : 0;
        }
    }

    private void RefreshWindowsList()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var windows = WindowEnumerator.GetOpenWindows(hwnd);
        ComboWindows.ItemsSource = windows;
        if (windows.Count > 0) ComboWindows.SelectedIndex = 0;
    }

    private void ApplySettingsToUi()
    {
        var s = _settingsService.Current;

        RbModeRegion.IsChecked = s.CaptureMode == CaptureMode.Region;
        RbModeScreen.IsChecked = s.CaptureMode == CaptureMode.FullScreen;
        RbModeWindow.IsChecked = s.CaptureMode == CaptureMode.Window;
        UpdateRegionLabel();

        ChkAdvancedMode.IsChecked = s.IsAdvancedMode;
        RbPresetReport.IsChecked = s.QualityPreset == QualityPreset.Report;
        RbPresetStandard.IsChecked = s.QualityPreset == QualityPreset.Standard;
        RbPresetMax.IsChecked = s.QualityPreset == QualityPreset.MaxQuality;

        // Restore Pro settings
        SelectComboByContent(ComboFps, s.ManualFps.ToString());
        SelectComboByTag(ComboResolution, s.ManualResolution.ToString());
        SelectComboByTag(ComboEncoder, s.EncoderOption.ToString());
        SelectComboByTag(ComboEncoderSpeed, s.EncoderSpeed.ToString());
        SelectComboByTag(ComboChroma, s.ChromaFormat.ToString());
        SelectComboByTag(ComboContainer, s.ContainerFormat.ToString());
        SelectComboByTag(ComboRateControl, s.RateControlMode.ToString());
        SelectComboByTag(ComboAudioBitrate, s.AudioBitrateKbps.ToString());
        SelectComboByTag(ComboH264Profile, s.H264Profile.ToString());
        SelectComboByTag(ComboKeyframe, s.KeyframeIntervalSec.ToString());
        ChkCaptureCursor.IsChecked = s.CaptureCursor;
        ChkHighPriority.IsChecked = s.HighProcessPriority;
        TxtQualityValue.Text = s.RateControlMode == RateControlMode.Crf ? s.CrfValue.ToString() : s.BitrateKbps.ToString();

        ChkSystemAudio.IsChecked = s.CaptureSystemAudio;
        SliderSystemVolume.Value = s.SystemAudioVolume;
        ChkMicAudio.IsChecked = s.CaptureMicrophone;
        SliderMicVolume.Value = s.MicrophoneVolume;
        ChkNoiseSuppression.IsChecked = s.EnableNoiseSuppression;
        SelectComboByTag(ComboDenoiseLevel, s.NoiseSuppressionLevel.ToString());
        ChkSeparateTracks.IsChecked = s.SeparateAudioTracks;

        ChkWebcam.IsChecked = s.EnableWebcamOverlay;
        ChkWebcamCircle.IsChecked = s.WebcamCircleShape;
        ChkWebcamMirror.IsChecked = s.WebcamMirror;
        ChkClickHighlight.IsChecked = s.EnableClickHighlight;
        ChkKeystrokeHud.IsChecked = s.EnableKeystrokeHud;
        ChkAutoFadeDraw.IsChecked = s.AutoFadeAnnotations;

        TxtOutputDir.Text = s.OutputDirectory;
        TxtFilePattern.Text = s.FileNamePattern;
        ChkCountdown.IsChecked = s.CountdownEnabled;
        ChkPreviewAfterStop.IsChecked = s.ShowPreviewAfterStop;
        ChkCopyScreenshotClipboard.IsChecked = s.CopyScreenshotToClipboard;
        SelectComboByTag(ComboAutoStop, s.AutoStopMinutes.ToString());

        TxtHotkeyStartStop.Text = s.HotkeyStartStop;
        TxtHotkeyPause.Text = s.HotkeyPauseResume;
        TxtHotkeyScreenshot.Text = s.HotkeyScreenshot;
        TxtHotkeyDraw.Text = s.HotkeyDraw;
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                break;
            }
        }
    }

    private static void SelectComboByContent(System.Windows.Controls.ComboBox cb, string content)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Content?.ToString(), content, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                break;
            }
        }
    }

    private void SaveUiToSettings()
    {
        var s = _settingsService.Current;

        if (RbModeRegion.IsChecked == true) s.CaptureMode = CaptureMode.Region;
        else if (RbModeScreen.IsChecked == true) s.CaptureMode = CaptureMode.FullScreen;
        else if (RbModeWindow.IsChecked == true) s.CaptureMode = CaptureMode.Window;

        s.IsAdvancedMode = ChkAdvancedMode.IsChecked == true;
        if (RbPresetReport.IsChecked == true) s.QualityPreset = QualityPreset.Report;
        else if (RbPresetMax.IsChecked == true) s.QualityPreset = QualityPreset.MaxQuality;
        else s.QualityPreset = QualityPreset.Standard;

        if (ComboFps.SelectedItem is ComboBoxItem fpsItem && int.TryParse(fpsItem.Content?.ToString(), out int fps))
            s.ManualFps = fps;

        if (ComboResolution.SelectedItem is ComboBoxItem resItem && Enum.TryParse<ResolutionOption>(resItem.Tag?.ToString(), out var res))
            s.ManualResolution = res;

        if (ComboEncoder.SelectedItem is ComboBoxItem encItem && Enum.TryParse<VideoEncoderOption>(encItem.Tag?.ToString(), out var enc))
            s.EncoderOption = enc;

        if (ComboEncoderSpeed.SelectedItem is ComboBoxItem spdItem && Enum.TryParse<EncoderSpeedPreset>(spdItem.Tag?.ToString(), out var spd))
            s.EncoderSpeed = spd;

        if (ComboChroma.SelectedItem is ComboBoxItem chrItem && Enum.TryParse<ChromaFormatOption>(chrItem.Tag?.ToString(), out var chr))
            s.ChromaFormat = chr;

        if (ComboContainer.SelectedItem is ComboBoxItem contItem && Enum.TryParse<ContainerFormat>(contItem.Tag?.ToString(), out var cont))
            s.ContainerFormat = cont;

        if (ComboRateControl.SelectedItem is ComboBoxItem rcItem && Enum.TryParse<RateControlMode>(rcItem.Tag?.ToString(), out var rc))
            s.RateControlMode = rc;

        if (ComboAudioBitrate.SelectedItem is ComboBoxItem audItem && int.TryParse(audItem.Tag?.ToString(), out int audKbps))
            s.AudioBitrateKbps = audKbps;

        if (ComboH264Profile.SelectedItem is ComboBoxItem profItem && Enum.TryParse<H264ProfileOption>(profItem.Tag?.ToString(), out var prof))
            s.H264Profile = prof;

        if (ComboKeyframe.SelectedItem is ComboBoxItem kfItem && int.TryParse(kfItem.Tag?.ToString(), out int kfSec))
            s.KeyframeIntervalSec = kfSec;

        s.CaptureCursor = ChkCaptureCursor.IsChecked == true;
        s.HighProcessPriority = ChkHighPriority.IsChecked == true;

        if (int.TryParse(TxtQualityValue.Text, out int qVal))
        {
            if (s.RateControlMode == RateControlMode.Crf) s.CrfValue = qVal;
            else s.BitrateKbps = qVal;
        }

        s.CaptureSystemAudio = ChkSystemAudio.IsChecked == true;
        s.SystemAudioVolume = SliderSystemVolume.Value;
        s.CaptureMicrophone = ChkMicAudio.IsChecked == true;
        s.MicrophoneVolume = SliderMicVolume.Value;
        s.EnableNoiseSuppression = ChkNoiseSuppression.IsChecked == true;
        if (ComboDenoiseLevel.SelectedItem is ComboBoxItem denItem && Enum.TryParse<NoiseSuppressionLevel>(denItem.Tag?.ToString(), out var den))
            s.NoiseSuppressionLevel = den;
        s.SeparateAudioTracks = ChkSeparateTracks.IsChecked == true;
        if (ComboMics.SelectedItem is AudioDeviceInfo mic)
            s.SelectedMicrophoneId = mic.Id;

        s.EnableWebcamOverlay = ChkWebcam.IsChecked == true;
        if (ComboWebcams.SelectedItem is WebcamDeviceInfo cam)
            s.SelectedWebcamId = cam.Id;
        s.WebcamCircleShape = ChkWebcamCircle.IsChecked == true;
        s.WebcamMirror = ChkWebcamMirror.IsChecked == true;
        s.EnableClickHighlight = ChkClickHighlight.IsChecked == true;
        s.EnableKeystrokeHud = ChkKeystrokeHud.IsChecked == true;
        s.AutoFadeAnnotations = ChkAutoFadeDraw.IsChecked == true;

        if (!string.IsNullOrWhiteSpace(TxtOutputDir.Text))
            s.OutputDirectory = TxtOutputDir.Text.Trim();

        if (!string.IsNullOrWhiteSpace(TxtFilePattern.Text))
            s.FileNamePattern = TxtFilePattern.Text.Trim();

        s.CountdownEnabled = ChkCountdown.IsChecked == true;
        s.ShowPreviewAfterStop = ChkPreviewAfterStop.IsChecked == true;
        s.CopyScreenshotToClipboard = ChkCopyScreenshotClipboard.IsChecked == true;
        if (ComboAutoStop.SelectedItem is ComboBoxItem autoItem && int.TryParse(autoItem.Tag?.ToString(), out int autoMin))
            s.AutoStopMinutes = autoMin;

        s.HotkeyStartStop = TxtHotkeyStartStop.Text.Trim();
        s.HotkeyPauseResume = TxtHotkeyPause.Text.Trim();
        s.HotkeyScreenshot = TxtHotkeyScreenshot.Text.Trim();
        s.HotkeyDraw = TxtHotkeyDraw.Text.Trim();
        RegisterHotkeysWithFeedback(s);

        _settingsService.Save();
    }

    private void UpdateRegionLabel()
    {
        var r = _settingsService.Current.LastRegion;
        RegionInfoText.Text = $"Область: {r.Width} × {r.Height} px (X:{r.X}, Y:{r.Y})";
    }

    private void OnCaptureModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        PanelRegion.Visibility = RbModeRegion.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelScreen.Visibility = RbModeScreen.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelWindow.Visibility = RbModeWindow.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNavTabChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TabCapture.Visibility = TabBtnCapture.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabAudio.Visibility = TabBtnAudio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabLibrary.Visibility = TabBtnLibrary.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabSettings.Visibility = TabBtnSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (TabBtnLibrary.IsChecked == true)
            RefreshLibrary();
    }

    private void OnAdvancedToggle(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool adv = ChkAdvancedMode.IsChecked == true;
        PanelSimplePresets.Visibility = adv ? Visibility.Collapsed : Visibility.Visible;
        PanelAdvanced.Visibility = adv ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRateControlChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        bool isCrf = (ComboRateControl.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "Crf";
        QualityValueLabel.Text = isCrf ? "CRF (10-40, ниже = лучше)" : "Битрейт (500-100000 kbps)";
        TxtQualityValue.Text = isCrf ? "22" : "12000";
    }

    private void OnSelectRegionClick(object sender, RoutedEventArgs e)
    {
        Hide();
        var selector = new RegionSelectorWindow(_settingsService.Current.LastRegion);
        if (selector.ShowDialog() == true && selector.SelectedRegion != null)
        {
            _settingsService.Current.LastRegion = selector.SelectedRegion;
            _settingsService.Save();
            UpdateRegionLabel();

            if (selector.ResultAction == RegionSelectorWindow.RegionSelectionAction.StartRecording)
            {
                RbModeRegion.IsChecked = true;
                ToggleRecording();
                return;
            }

            if (selector.ResultAction == RegionSelectorWindow.RegionSelectionAction.TakeScreenshot)
            {
                RbModeRegion.IsChecked = true;
                TakeScreenshot();
                Show();
                return;
            }
        }
        Show();
    }

    private void OnRefreshWindowsClick(object sender, RoutedEventArgs e) => RefreshWindowsList();

    private void OnAudioSettingChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RestartAudioMonitoring();
    }

    private void OnAudioVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _audioMixer.UpdateSettings(
            ChkSystemAudio.IsChecked == true,
            SliderSystemVolume.Value,
            ChkMicAudio.IsChecked == true,
            SliderMicVolume.Value,
            _isMicMuted);
    }

    private void OnMicDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RestartAudioMonitoring();
    }

    private void RestartAudioMonitoring()
    {
        string? micId = (ComboMics.SelectedItem as AudioDeviceInfo)?.Id;
        _audioMixer.StartMonitoring(
            ChkSystemAudio.IsChecked == true,
            ChkMicAudio.IsChecked == true,
            micId);
        _audioMixer.UpdateSettings(
            ChkSystemAudio.IsChecked == true,
            SliderSystemVolume.Value,
            ChkMicAudio.IsChecked == true,
            SliderMicVolume.Value,
            _isMicMuted);
    }

    private void OnBrowseOutputClick(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            SelectedPath = TxtOutputDir.Text
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            TxtOutputDir.Text = dlg.SelectedPath;
        }
    }

    private void OnStartRecordClick(object sender, RoutedEventArgs e) => ToggleRecording();
    private void OnScreenshotClick(object sender, RoutedEventArgs e) => TakeScreenshot();

    private async void ToggleRecording()
    {
        if (_isRecording)
        {
            await StopRecordingAsync();
        }
        else
        {
            await StartRecordingAsync();
        }
    }

    private async Task StartRecordingAsync()
    {
        if (_ffmpegPath == null)
        {
            System.Windows.MessageBox.Show("Не найден ffmpeg.exe.", "ScreenFlow", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SaveUiToSettings();
        var s = _settingsService.Current;

        if (s.CaptureMode == CaptureMode.Window && ComboWindows.SelectedItem == null)
        {
            System.Windows.MessageBox.Show("Выберите окно для захвата.", "ScreenFlow", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (s.CountdownEnabled)
        {
            Hide();
            await ShowCountdownAsync();
        }
        else
        {
            Hide();
        }

        int targetFps = s.IsAdvancedMode
            ? s.ManualFps
            : s.QualityPreset switch
            {
                QualityPreset.Report => 24,
                QualityPreset.Standard => 60,
                QualityPreset.MaxQuality => 60,
                _ => 30
            };

        try
        {
            _captureEngine = CascadeCaptureFactory.CreateAndInitialize(
                s.CaptureMode,
                ComboMonitors.SelectedItem as MonitorInfo,
                s.LastRegion,
                ComboWindows.SelectedItem as WindowInfo,
                targetFps,
                out _);

            if (_captureEngine is WgcCaptureEngine wgc)
                wgc.CaptureCursor = s.CaptureCursor;

            if (s.HighProcessPriority)
            {
                try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High; } catch { }
            }

            var audioPipes = _audioMixer.StartPipeStreaming(s.SeparateAudioTracks);

            _recordingSession = new FfmpegRecordingSession(_ffmpegPath, _captureEngine);
            await _recordingSession.StartAsync(s, audioPipes, s.OutputDirectory);

            _isRecording = true;
            _isPaused = false;
            _isMicMuted = false;
            _isDrawingActive = false;
            _recordedClicks.Clear();

            if (s.CaptureMode == CaptureMode.Region)
                _activeCaptureBounds = s.LastRegion;
            else if (ComboMonitors.SelectedItem is MonitorInfo mon)
                _activeCaptureBounds = new CaptureRegion(mon.X, mon.Y, mon.Width, mon.Height);
            else
            {
                var vb = DpiHelper.GetVirtualScreenBounds();
                _activeCaptureBounds = new CaptureRegion(vb.X, vb.Y, vb.Width, vb.Height);
            }

            if (s.CaptureMode == CaptureMode.Region)
            {
                _borderOverlay = new RecordingBorderOverlay(s.LastRegion);
                _borderOverlay.RegionChanged += OnLiveRegionChanged;
                _borderOverlay.Show();
            }

            if (s.EnableWebcamOverlay)
            {
                _webcamOverlay = new WebcamOverlayWindow(s.WebcamCircleShape, s.WebcamMirror, s.SelectedWebcamId);
                _webcamOverlay.Show();
            }

            if (s.EnableClickHighlight || s.EnableKeystrokeHud)
            {
                _keystrokeOverlay = new KeystrokeAndClickOverlay();
                _keystrokeOverlay.Show();
            }

            // Always monitor mouse clicks during recording for post-recording Auto-Zoom
            _inputMonitor.KeyComboPressed += OnKeyComboPressed;
            _inputMonitor.MouseClicked += OnMouseClicked;
            _inputMonitor.SetPaused(false);
            _inputMonitor.Start(s.EnableKeystrokeHud, true);

            _annotationOverlay = new AnnotationOverlayWindow(s.AutoFadeAnnotations);
            _annotationOverlay.DrawingModeExited += () => _isDrawingActive = false;
            _annotationOverlay.Show();
            _annotationOverlay.SetInteractive(false);

            _floatingBar = new FloatingControlBar(s.CaptureMode == CaptureMode.Region, s.CaptureMode == CaptureMode.Region ? s.LastRegion : null);
            _floatingBar.PauseResumeRequested += TogglePause;
            _floatingBar.StopRequested += async () => await StopRecordingAsync();
            _floatingBar.MuteMicRequested += ToggleMicMute;
            _floatingBar.MoveRegionRequested += MoveRegionDuringPause;
            _floatingBar.ScreenshotRequested += TakeScreenshot;
            _floatingBar.DrawRequested += ToggleAnnotationMode;
            _floatingBar.Show();

            _uiTimer.Start();
            _trayService.UpdateRecordingState(true, false);
        }
        catch (Exception ex)
        {
            CleanupRecordingObjects();
            Show();
            System.Windows.MessageBox.Show($"Ошибка запуска записи:\n{ex.Message}", "ScreenFlow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task StopRecordingAsync()
    {
        if (!_isRecording || _recordingSession == null) return;

        _uiTimer.Stop();
        _floatingBar?.Close();
        _floatingBar = null;

        _audioMixer.StopPipeStreaming();
        var result = await _recordingSession.StopAndFinalizeAsync();
        if (_recordedClicks.Count > 0)
            result = result with { ClickEvents = _recordedClicks.ToList() };

        CleanupRecordingObjects();
        _isRecording = false;
        _isPaused = false;
        _trayService.UpdateRecordingState(false, false);
        RefreshLibrary();

        if (_settingsService.Current.ShowPreviewAfterStop && File.Exists(result.OutputPath))
        {
            var preview = new PostRecordingWindow(result);
            preview.Show();
        }
        else
        {
            _trayService.ShowBalloon("Запись сохранена", Path.GetFileName(result.OutputPath));
        }

        Show();
    }

    private void TogglePause()
    {
        if (!_isRecording || _recordingSession == null) return;

        _isPaused = !_isPaused;
        _inputMonitor.SetPaused(_isPaused);
        if (_isPaused)
        {
            _recordingSession.Pause();
            _audioMixer.Pause();
        }
        else
        {
            _audioMixer.Resume();
            _recordingSession.Resume();
        }

        _floatingBar?.UpdateState(_isPaused, _isMicMuted);
        _trayService.UpdateRecordingState(true, _isPaused);
    }

    private void ToggleMicMute()
    {
        _isMicMuted = !_isMicMuted;
        _audioMixer.UpdateSettings(
            ChkSystemAudio.IsChecked == true,
            SliderSystemVolume.Value,
            ChkMicAudio.IsChecked == true,
            SliderMicVolume.Value,
            _isMicMuted);
        _floatingBar?.UpdateState(_isPaused, _isMicMuted);
    }

    private void OnLiveRegionChanged(CaptureRegion region)
    {
        if (!_isRecording || _captureEngine == null) return;
        _activeCaptureBounds = region;
        _settingsService.Current.LastRegion = region;
        _captureEngine.UpdateRegion(region);
        _floatingBar?.UpdateRegion(region);
        UpdateRegionLabel();
    }

    private void MoveRegionDuringPause()
    {
        if (!_isRecording || _captureEngine == null) return;

        var selector = new RegionSelectorWindow(_settingsService.Current.LastRegion, moveOnlyMode: true);
        if (selector.ShowDialog() == true && selector.SelectedRegion != null)
        {
            _activeCaptureBounds = selector.SelectedRegion;
            _settingsService.Current.LastRegion = selector.SelectedRegion;
            _settingsService.Save();
            _captureEngine.UpdateRegion(selector.SelectedRegion);
            _borderOverlay?.UpdateBounds(selector.SelectedRegion);
            _floatingBar?.UpdateRegion(selector.SelectedRegion);
            UpdateRegionLabel();
        }
    }

    private void ToggleAnnotationMode()
    {
        if (!_isRecording || _annotationOverlay == null) return;
        _isDrawingActive = !_isDrawingActive;
        _annotationOverlay.SetInteractive(_isDrawingActive);
    }

    private void OnKeyComboPressed(string combo) => Dispatcher.BeginInvoke(() => _keystrokeOverlay?.ShowKeyCombo(combo));
    private void OnMouseClicked(int x, int y, bool isRight)
    {
        if (_isRecording && !_isPaused && _recordingSession != null && _activeCaptureBounds.Width > 0 && _activeCaptureBounds.Height > 0)
        {
            double nx = (x - _activeCaptureBounds.X) / (double)_activeCaptureBounds.Width;
            double ny = (y - _activeCaptureBounds.Y) / (double)_activeCaptureBounds.Height;
            if (nx >= 0 && nx <= 1 && ny >= 0 && ny <= 1)
            {
                _recordedClicks.Add(new ClickZoomEvent(_recordingSession.ActiveDuration.TotalSeconds, nx, ny));
            }
        }
        if (_settingsService.Current.EnableClickHighlight)
            Dispatcher.BeginInvoke(() => _keystrokeOverlay?.ShowClickRipple(x, y, isRight));
    }

    private void TakeScreenshot()
    {
        SaveUiToSettings();
        var s = _settingsService.Current;

        try
        {
            using var engine = CascadeCaptureFactory.CreateAndInitialize(
                s.CaptureMode,
                ComboMonitors.SelectedItem as MonitorInfo,
                s.LastRegion,
                ComboWindows.SelectedItem as WindowInfo,
                30,
                out _);

            var data = engine.CaptureSingleFrame(out int w, out int h);
            if (data != null)
            {
                string fileName = $"Скриншот_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png";
                string outPath = Path.Combine(s.OutputDirectory, fileName);
                FfmpegRecordingSession.SavePngScreenshot(data, w, h, outPath);

                if (s.CopyScreenshotToClipboard && File.Exists(outPath))
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(outPath);
                    bmp.EndInit();
                    bmp.Freeze();
                    System.Windows.Clipboard.SetImage(bmp);
                }

                RefreshLibrary();
                _trayService.ShowBalloon("Скриншот сохранен", s.CopyScreenshotToClipboard
                    ? $"{fileName} (скопирован в буфер)"
                    : fileName);

                if (!_isRecording && s.ShowPreviewAfterStop && File.Exists(outPath))
                {
                    var editor = new ScreenshotEditorWindow(outPath);
                    editor.Show();
                }
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Ошибка скриншота: {ex.Message}", "ScreenFlow", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static async Task ShowCountdownAsync()
    {
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            Width = 180,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };

        var tb = new TextBlock
        {
            FontSize = 84,
            FontWeight = FontWeights.Bold,
            Foreground = System.Windows.Media.Brushes.White,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        win.Content = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 15, 23, 42)),
            CornerRadius = new CornerRadius(90),
            Child = tb
        };

        win.Show();
        for (int i = 3; i >= 1; i--)
        {
            tb.Text = i.ToString();
            await Task.Delay(750);
        }
        win.Close();
    }

    private void CleanupRecordingObjects()
    {
        _inputMonitor.KeyComboPressed -= OnKeyComboPressed;
        _inputMonitor.MouseClicked -= OnMouseClicked;
        _inputMonitor.Stop();

        _borderOverlay?.Close();
        _borderOverlay = null;
        _webcamOverlay?.Close();
        _webcamOverlay = null;
        _keystrokeOverlay?.Close();
        _keystrokeOverlay = null;
        _annotationOverlay?.Close();
        _annotationOverlay = null;
        _isDrawingActive = false;

        _recordingSession?.Dispose();
        _recordingSession = null;
        _captureEngine?.Dispose();
        _captureEngine = null;

        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal; } catch { }
    }

    public void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    private sealed record LibraryItem(string Icon, string FileName, string Subtitle, string FullPath);

    private void RefreshLibrary()
    {
        string dir = _settingsService.Current.OutputDirectory;
        if (!Directory.Exists(dir))
        {
            LibraryItemsControl.ItemsSource = null;
            LibraryEmptyText.Visibility = Visibility.Visible;
            return;
        }

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".gif", ".png", ".jpg" };
        var files = new DirectoryInfo(dir)
            .GetFiles()
            .Where(f => exts.Contains(f.Extension) && !f.Name.StartsWith('.'))
            .OrderByDescending(f => f.LastWriteTime)
            .Take(25)
            .Select(f =>
            {
                bool isImage = f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                               f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase);
                string icon = isImage ? "🖼" : "🎬";
                double mb = f.Length / (1024.0 * 1024.0);
                string sizeStr = mb >= 1.0 ? $"{mb:F1} МБ" : $"{Math.Max(1, f.Length / 1024)} КБ";
                return new LibraryItem(icon, f.Name, $"{f.LastWriteTime:dd.MM.yyyy HH:mm}  •  {sizeStr}", f.FullName);
            })
            .ToList();

        LibraryItemsControl.ItemsSource = files;
        LibraryEmptyText.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRefreshLibraryClick(object sender, RoutedEventArgs e) => RefreshLibrary();

    private void OnOpenOutputFolderClick(object sender, RoutedEventArgs e)
    {
        string dir = _settingsService.Current.OutputDirectory;
        Directory.CreateDirectory(dir);
        System.Diagnostics.Process.Start("explorer.exe", dir);
    }

    private void OnLibraryOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string path || !File.Exists(path)) return;

        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            var editor = new ScreenshotEditorWindow(path);
            editor.Show();
            return;
        }

        var info = new FileInfo(path);
        var res = new RecordingResult(path, path, TimeSpan.FromSeconds(10), info.Length, "Файл", "—");
        var preview = new PostRecordingWindow(res);
        preview.Show();
    }

    private void OnLibraryCopyClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string path || !File.Exists(path)) return;

        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            System.Windows.Clipboard.SetImage(bmp);
        }
        else
        {
            var files = new System.Collections.Specialized.StringCollection { path };
            System.Windows.Clipboard.SetFileDropList(files);
        }
        _trayService.ShowBalloon("Скопировано", Path.GetFileName(path));
    }

    private void OnLibraryDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string path || !File.Exists(path)) return;

        var res = System.Windows.MessageBox.Show(
            $"Переместить файл «{Path.GetFileName(path)}» в Корзину?",
            "Удаление файла — ScreenFlow",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            RefreshLibrary();
        }
        catch { }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting && _settingsService.Current.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        SaveUiToSettings();
        _hotkeyService.Dispose();
        _trayService.Dispose();
        _audioMixer.Dispose();
        CleanupRecordingObjects();
    }
}
