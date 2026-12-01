using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using ScreenFlow.App.Models;

namespace ScreenFlow.App.UI.Overlays;

public partial class WebcamOverlayWindow : Window
{
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private WriteableBitmap? _bitmap;
    private byte[]? _pixelBuffer;
    private readonly string? _cameraId;

    public WebcamOverlayWindow(bool circleShape, bool mirror, string? cameraId = null)
    {
        InitializeComponent();
        _cameraId = cameraId;
        ApplyStyle(circleShape, mirror);

        Loaded += async (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 28;
            Top = wa.Bottom - Height - 84;
            await StartCameraAsync();
        };

        Closed += async (_, _) => await StopCameraAsync();
    }

    public static async Task<List<WebcamDeviceInfo>> GetWebcamsAsync()
    {
        var list = new List<WebcamDeviceInfo>();
        try
        {
            var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            foreach (var d in devices)
            {
                list.Add(new WebcamDeviceInfo(d.Id, d.Name));
            }
        }
        catch { }
        return list;
    }

    public void ApplyStyle(bool circleShape, bool mirror)
    {
        if (circleShape)
        {
            Width = 190;
            Height = 190;
            FrameBorder.CornerRadius = new CornerRadius(95);
        }
        else
        {
            Width = 240;
            Height = 160;
            FrameBorder.CornerRadius = new CornerRadius(16);
        }
        MirrorTransform.ScaleX = mirror ? -1 : 1;
    }

    private async Task StartCameraAsync()
    {
        try
        {
            _mediaCapture = new MediaCapture();
            var initSettings = new MediaCaptureInitializationSettings
            {
                StreamingCaptureMode = StreamingCaptureMode.Video,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            };
            if (!string.IsNullOrEmpty(_cameraId))
                initSettings.VideoDeviceId = _cameraId;

            await _mediaCapture.InitializeAsync(initSettings);

            var frameSource = _mediaCapture.FrameSources.Values
                .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);

            if (frameSource == null)
            {
                StatusText.Text = "Камера не найдена";
                return;
            }

            _frameReader = await _mediaCapture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Bgra8);
            _frameReader.FrameArrived += OnFrameArrived;
            await _frameReader.StartAsync();
            Dispatcher.Invoke(() => StatusText.Visibility = Visibility.Collapsed);
        }
        catch
        {
            Dispatcher.Invoke(() => StatusText.Text = "Нет доступа к камере");
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        using var frame = sender.TryAcquireLatestFrame();
        var sbmp = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (sbmp == null) return;

        using var bgra = sbmp.BitmapPixelFormat == BitmapPixelFormat.Bgra8
            ? sbmp
            : SoftwareBitmap.Convert(sbmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

        int w = bgra.PixelWidth;
        int h = bgra.PixelHeight;
        int needed = w * h * 4;
        if (_pixelBuffer == null || _pixelBuffer.Length != needed)
            _pixelBuffer = new byte[needed];
        byte[] pixels = _pixelBuffer;
        bgra.CopyToBuffer(pixels.AsBuffer());

        Dispatcher.BeginInvoke(() =>
        {
            if (_bitmap == null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
            {
                _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                WebcamImage.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        });
    }

    private async Task StopCameraAsync()
    {
        if (_frameReader != null)
        {
            _frameReader.FrameArrived -= OnFrameArrived;
            try { await _frameReader.StopAsync(); } catch { }
            _frameReader.Dispose();
            _frameReader = null;
        }
        _mediaCapture?.Dispose();
        _mediaCapture = null;
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }
}
