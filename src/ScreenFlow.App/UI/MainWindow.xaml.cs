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

    private bool _isRecording;
    private bool _isPaused;
    private bool _isMicMuted;
    private bool _isExiting;

    public MainWindow()
    {
        InitializeComponent();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _uiTimer.Tick += (_, _) =>
        {
            if (_isRecording && _recordingSession != null)
            {
                _floatingBar?.UpdateTimer(_recordingSession.ActiveDuration);
            }
        };

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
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
        RestartAudioMonitoring();

        var hwnd = new WindowInteropHelper(this).Handle;
        _hotkeyService.Initialize(this);
        _hotkeyService.StartStopPressed += () => Dispatcher.Invoke(ToggleRecording);
        _hotkeyService.PauseResumePressed += () => Dispatcher.Invoke(TogglePause);
        _hotkeyService.ScreenshotPressed += () => Dispatcher.Invoke(TakeScreenshot);
        _hotkeyService.DrawPressed += () => Dispatcher.Invoke(ToggleAnnotationMode);

        var s = _settingsService.Current;
        _hotkeyService.RegisterAll(s.HotkeyStartStop, s.HotkeyPauseResume, s.HotkeyScreenshot, s.HotkeyDraw);

        _trayService.ShowWindowRequested += () => Dispatcher.Invoke(RestoreFromTray);
        _trayService.StartStopRequested += () => Dispatcher.Invoke(ToggleRecording);
        _trayService.PauseResumeRequested += () => Dispatcher.Invoke(TogglePause);
        _trayService.ScreenshotRequested += () => Dispatcher.Invoke(TakeScreenshot);
        _trayService.CheckUpdatesRequested += () => Dispatcher.Invoke(() =>
        {
            RestoreFromTray();
            TabBtnSettings.IsChecked = true;
            if (_pendingUpdate != null)
                OnInstallUpdateClick(this, new RoutedEventArgs());
            else
                OnCheckUpdatesClick(this, new RoutedEventArgs());
        });
        _trayService.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        UpdateVersionText.Text = $"Версия: {UpdateService.CurrentVersion.ToString(3)}";
        _ = CheckForUpdatesSilentlyAsync();
    }

    private void ShowUpdateFoundUi(UpdateInfo info)
    {
        _pendingUpdate = info;
        string notes = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "Нажмите «Обновить» для установки." : info.ReleaseNotes;
        UpdateBannerTitle.Text = $"Доступно обновление {info.TagName}";
        UpdateBannerNotes.Text = notes;
        UpdateBanner.Visibility = Visibility.Visible;

        UpdateStatusText.Text = $"Доступна версия {info.TagName}!\n{notes}".Trim();
        UpdateStatusText.Foreground = System.Windows.Media.Brushes.LightSkyBlue;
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
                UpdateBanner.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = "У вас установлена самая свежая версия.";
                UpdateStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
                BtnInstallUpdate.Visibility = Visibility.Collapsed;
            }
        }
        catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            UpdateStatusText.Text = "На GitHub пока нет опубликованных релизов.";
        }
        catch
        {
            UpdateStatusText.Text = "Не удалось проверить обновления (проверьте интернет).";
        }
        BtnCheckUpdates.IsEnabled = true;
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        BtnInstallUpdate.IsEnabled = false;
        BtnCheckUpdates.IsEnabled = false;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateStatusText.Text = $"Загрузка ScreenFlow {_pendingUpdate.TagName}...";

        try
        {
            var progress = new Progress<double>(p => UpdateProgress.Value = p);
            bool started = await UpdateService.DownloadAndInstallAsync(_pendingUpdate, progress);
            if (started)
            {
                _isExiting = true;
                System.Windows.Application.Current.Shutdown();
                return;
            }
            UpdateStatusText.Text = "В релизе не найден подходящий файл обновления.";
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Ошибка загрузки обновления: {ex.Message}";
        }

        BtnInstallUpdate.IsEnabled = true;
        BtnCheckUpdates.IsEnabled = true;
    }

    private void OnOpenChangelogClick(object sender, RoutedEventArgs e)
    {
        var win = new ChangelogWindow { Owner = this };
        win.ShowDialog();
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
        SelectComboByTag(ComboEncoder, s.EncoderOption.ToString());
        SelectComboByTag(ComboContainer, s.ContainerFormat.ToString());
        SelectComboByTag(ComboRateControl, s.RateControlMode.ToString());
        TxtQualityValue.Text = s.RateControlMode == RateControlMode.Crf ? s.CrfValue.ToString() : s.BitrateKbps.ToString();

        ChkSystemAudio.IsChecked = s.CaptureSystemAudio;
        SliderSystemVolume.Value = s.SystemAudioVolume;
        ChkMicAudio.IsChecked = s.CaptureMicrophone;
        SliderMicVolume.Value = s.MicrophoneVolume;
        ChkNoiseSuppression.IsChecked = s.EnableNoiseSuppression;
        ChkSeparateTracks.IsChecked = s.SeparateAudioTracks;

        ChkWebcam.IsChecked = s.EnableWebcamOverlay;
        ChkWebcamCircle.IsChecked = s.WebcamCircleShape;
        ChkWebcamMirror.IsChecked = s.WebcamMirror;
        ChkClickHighlight.IsChecked = s.EnableClickHighlight;
        ChkKeystrokeHud.IsChecked = s.EnableKeystrokeHud;
        ChkAutoFadeDraw.IsChecked = s.AutoFadeAnnotations;

        TxtOutputDir.Text = s.OutputDirectory;
        ChkCountdown.IsChecked = s.CountdownEnabled;
        ChkPreviewAfterStop.IsChecked = s.ShowPreviewAfterStop;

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

        if (ComboEncoder.SelectedItem is ComboBoxItem encItem && Enum.TryParse<VideoEncoderOption>(encItem.Tag?.ToString(), out var enc))
            s.EncoderOption = enc;

        if (ComboContainer.SelectedItem is ComboBoxItem contItem && Enum.TryParse<ContainerFormat>(contItem.Tag?.ToString(), out var cont))
            s.ContainerFormat = cont;

        if (ComboRateControl.SelectedItem is ComboBoxItem rcItem && Enum.TryParse<RateControlMode>(rcItem.Tag?.ToString(), out var rc))
            s.RateControlMode = rc;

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
        s.SeparateAudioTracks = ChkSeparateTracks.IsChecked == true;
        if (ComboMics.SelectedItem is AudioDeviceInfo mic)
            s.SelectedMicrophoneId = mic.Id;

        s.EnableWebcamOverlay = ChkWebcam.IsChecked == true;
        s.WebcamCircleShape = ChkWebcamCircle.IsChecked == true;
        s.WebcamMirror = ChkWebcamMirror.IsChecked == true;
        s.EnableClickHighlight = ChkClickHighlight.IsChecked == true;
        s.EnableKeystrokeHud = ChkKeystrokeHud.IsChecked == true;
        s.AutoFadeAnnotations = ChkAutoFadeDraw.IsChecked == true;

        if (!string.IsNullOrWhiteSpace(TxtOutputDir.Text))
            s.OutputDirectory = TxtOutputDir.Text.Trim();

        s.CountdownEnabled = ChkCountdown.IsChecked == true;
        s.ShowPreviewAfterStop = ChkPreviewAfterStop.IsChecked == true;

        s.HotkeyStartStop = TxtHotkeyStartStop.Text.Trim();
        s.HotkeyPauseResume = TxtHotkeyPause.Text.Trim();
        s.HotkeyScreenshot = TxtHotkeyScreenshot.Text.Trim();
        s.HotkeyDraw = TxtHotkeyDraw.Text.Trim();
        _hotkeyService.RegisterAll(s.HotkeyStartStop, s.HotkeyPauseResume, s.HotkeyScreenshot, s.HotkeyDraw);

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
        TabSettings.Visibility = TabBtnSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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
        QualityValueLabel.Text = isCrf ? "CRF (14-35, ниже = лучше)" : "Битрейт (kbps)";
        TxtQualityValue.Text = isCrf ? "22" : "6000";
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

            var audioPipes = _audioMixer.StartPipeStreaming(s.SeparateAudioTracks);

            _recordingSession = new FfmpegRecordingSession(_ffmpegPath, _captureEngine);
            await _recordingSession.StartAsync(s, audioPipes, s.OutputDirectory);

            _isRecording = true;
            _isPaused = false;
            _isMicMuted = false;
            _isDrawingActive = false;

            if (s.CaptureMode == CaptureMode.Region)
            {
                _borderOverlay = new RecordingBorderOverlay(s.LastRegion);
                _borderOverlay.Show();
            }

            if (s.EnableWebcamOverlay)
            {
                _webcamOverlay = new WebcamOverlayWindow(s.WebcamCircleShape, s.WebcamMirror);
                _webcamOverlay.Show();
            }

            if (s.EnableClickHighlight || s.EnableKeystrokeHud)
            {
                _keystrokeOverlay = new KeystrokeAndClickOverlay();
                _keystrokeOverlay.Show();
                _inputMonitor.KeyComboPressed += OnKeyComboPressed;
                _inputMonitor.MouseClicked += OnMouseClicked;
                _inputMonitor.Start(s.EnableKeystrokeHud, s.EnableClickHighlight);
            }

            _annotationOverlay = new AnnotationOverlayWindow(s.AutoFadeAnnotations);
            _annotationOverlay.DrawingModeExited += () => _isDrawingActive = false;
            _annotationOverlay.Show();
            _annotationOverlay.SetInteractive(false);

            _floatingBar = new FloatingControlBar(s.CaptureMode == CaptureMode.Region);
            _floatingBar.PauseResumeRequested += TogglePause;
            _floatingBar.StopRequested += async () => await StopRecordingAsync();
            _floatingBar.MuteMicRequested += ToggleMicMute;
            _floatingBar.MoveRegionRequested += MoveRegionDuringPause;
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

        CleanupRecordingObjects();
        _isRecording = false;
        _isPaused = false;
        _trayService.UpdateRecordingState(false, false);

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

    private void MoveRegionDuringPause()
    {
        if (!_isRecording || !_isPaused || _captureEngine == null) return;

        var selector = new RegionSelectorWindow(_settingsService.Current.LastRegion, moveOnlyMode: true);
        if (selector.ShowDialog() == true && selector.SelectedRegion != null)
        {
            _settingsService.Current.LastRegion = selector.SelectedRegion;
            _settingsService.Save();
            _captureEngine.UpdateRegion(selector.SelectedRegion);
            _borderOverlay?.UpdateBounds(selector.SelectedRegion);
            UpdateRegionLabel();
        }
    }

    private void ToggleAnnotationMode()
    {
        if (!_isRecording || _annotationOverlay == null) return;
        _isDrawingActive = !_isDrawingActive;
        _annotationOverlay.SetInteractive(_isDrawingActive);
    }

    private void OnKeyComboPressed(string combo) => _keystrokeOverlay?.ShowKeyCombo(combo);
    private void OnMouseClicked(int x, int y, bool isRight) => _keystrokeOverlay?.ShowClickRipple(x, y, isRight);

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
                _trayService.ShowBalloon("Скриншот сохранен", fileName);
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
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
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
