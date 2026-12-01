using System.IO.Pipes;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScreenFlow.App.Models;

namespace ScreenFlow.App.Services.Audio;

public sealed class AudioMixerService : IDisposable
{
    public event Action<float, float>? LevelsUpdated; // (systemLevel, micLevel)
    public event Action? MutedMicSpeechDetected;

    private DateTime _lastMutedSpeechAlert = DateTime.MinValue;

    private WasapiLoopbackCapture? _loopbackCapture;
    private WasapiCapture? _micCapture;

    private BufferedWaveProvider? _loopbackBuffer;
    private BufferedWaveProvider? _micBuffer;

    private ISampleProvider? _loopbackSampleProvider;
    private ISampleProvider? _micSampleProvider;

    private volatile bool _enableSystem = true;
    private volatile bool _enableMic = true;
    private volatile bool _isMicMuted;
    private volatile float _systemVolume = 1.0f;
    private volatile float _micVolume = 1.0f;

    private volatile float _currentSystemLevel;
    private volatile float _currentMicLevel;

    private volatile bool _isRecording;
    private volatile bool _isPaused;

    private NamedPipeServerStream? _audioPipe;
    private NamedPipeServerStream? _micPipe;
    private bool _separateTracks;
    private CancellationTokenSource? _mixCts;
    private Task? _mixTask;

    public sealed record AudioPipeConfig(string? MixedPipe, string? SystemPipe, string? MicPipe);

    public static List<AudioDeviceInfo> GetMicrophones()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                defaultId = def.ID;
            }
            catch { }

            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                list.Add(new AudioDeviceInfo(dev.ID, dev.FriendlyName, dev.ID == defaultId));
                dev.Dispose();
            }
        }
        catch { }
        return list;
    }

    public void StartMonitoring(bool enableSystem, bool enableMic, string? micDeviceId)
    {
        StopMonitoring();

        _enableSystem = enableSystem;
        _enableMic = enableMic;

        if (enableSystem)
        {
            try
            {
                _loopbackCapture = new WasapiLoopbackCapture();
                _loopbackBuffer = new BufferedWaveProvider(_loopbackCapture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(500)
                };
                _loopbackSampleProvider = ToStereo48k(_loopbackBuffer);
                _loopbackCapture.DataAvailable += OnLoopbackData;
                _loopbackCapture.StartRecording();
            }
            catch
            {
                _loopbackCapture?.Dispose();
                _loopbackCapture = null;
            }
        }

        if (enableMic)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                MMDevice? micDev = null;
                if (!string.IsNullOrEmpty(micDeviceId))
                {
                    try { micDev = enumerator.GetDevice(micDeviceId); } catch { }
                }
                micDev ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);

                _micCapture = new WasapiCapture(micDev);
                _micBuffer = new BufferedWaveProvider(_micCapture.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(500)
                };
                _micSampleProvider = ToStereo48k(_micBuffer);
                _micCapture.DataAvailable += OnMicData;
                _micCapture.StartRecording();
            }
            catch
            {
                _micCapture?.Dispose();
                _micCapture = null;
            }
        }
    }

    public void UpdateSettings(bool enableSystem, double systemVol, bool enableMic, double micVol, bool isMicMuted)
    {
        _enableSystem = enableSystem;
        _systemVolume = (float)Math.Clamp(systemVol, 0.0, 2.0);
        _enableMic = enableMic;
        _micVolume = (float)Math.Clamp(micVol, 0.0, 2.0);
        _isMicMuted = isMicMuted;
    }

    public AudioPipeConfig StartPipeStreaming(bool separateTracks = false)
    {
        if (!_enableSystem && !_enableMic)
            return new AudioPipeConfig(null, null, null);

        _separateTracks = separateTracks && _enableSystem && _enableMic;
        string sysPipeName = $"ScreenFlow_Audio_{Guid.NewGuid():N}";
        _audioPipe = new NamedPipeServerStream(sysPipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        string? micPipePath = null;
        if (_separateTracks)
        {
            string micPipeName = $"ScreenFlow_Mic_{Guid.NewGuid():N}";
            _micPipe = new NamedPipeServerStream(micPipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            micPipePath = $@"\\.\pipe\{micPipeName}";
        }

        _isRecording = true;
        _isPaused = false;
        _mixCts = new CancellationTokenSource();
        _mixTask = Task.Run(() => MixAndStreamLoop(_mixCts.Token));

        string mainPipePath = $@"\\.\pipe\{sysPipeName}";
        return _separateTracks
            ? new AudioPipeConfig(null, mainPipePath, micPipePath)
            : new AudioPipeConfig(mainPipePath, null, null);
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;

    public void StopPipeStreaming()
    {
        _isRecording = false;
        _mixCts?.Cancel();
        try { _mixTask?.Wait(1500); } catch { }
        _mixCts?.Dispose();
        _mixCts = null;

        try { _audioPipe?.Dispose(); } catch { }
        _audioPipe = null;
        try { _micPipe?.Dispose(); } catch { }
        _micPipe = null;
    }

    public void StopMonitoring()
    {
        StopPipeStreaming();

        if (_loopbackCapture != null)
        {
            _loopbackCapture.DataAvailable -= OnLoopbackData;
            try { _loopbackCapture.StopRecording(); } catch { }
            _loopbackCapture.Dispose();
            _loopbackCapture = null;
        }

        if (_micCapture != null)
        {
            _micCapture.DataAvailable -= OnMicData;
            try { _micCapture.StopRecording(); } catch { }
            _micCapture.Dispose();
            _micCapture = null;
        }

        _currentSystemLevel = 0;
        _currentMicLevel = 0;
        LevelsUpdated?.Invoke(0, 0);
    }

    private void OnLoopbackData(object? sender, WaveInEventArgs e)
    {
        if (_isRecording && !_isPaused && _enableSystem)
        {
            _loopbackBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }

        if (_loopbackCapture != null)
        {
            _currentSystemLevel = ComputePeak(e.Buffer, e.BytesRecorded, _loopbackCapture.WaveFormat) * _systemVolume;
            LevelsUpdated?.Invoke(Math.Clamp(_currentSystemLevel, 0f, 1f), Math.Clamp(_currentMicLevel, 0f, 1f));
        }
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (_isRecording && !_isPaused && _enableMic && !_isMicMuted)
        {
            _micBuffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }

        if (_micCapture != null)
        {
            float rawPeak = ComputePeak(e.Buffer, e.BytesRecorded, _micCapture.WaveFormat);
            if (_isRecording && !_isPaused && _enableMic && _isMicMuted && rawPeak > 0.12f)
            {
                if ((DateTime.UtcNow - _lastMutedSpeechAlert).TotalSeconds >= 10)
                {
                    _lastMutedSpeechAlert = DateTime.UtcNow;
                    MutedMicSpeechDetected?.Invoke();
                }
            }
            float peak = _isMicMuted ? 0f : rawPeak * _micVolume;
            _currentMicLevel = peak;
            LevelsUpdated?.Invoke(Math.Clamp(_currentSystemLevel, 0f, 1f), Math.Clamp(_currentMicLevel, 0f, 1f));
        }
    }

    private void MixAndStreamLoop(CancellationToken ct)
    {
        if (_audioPipe == null) return;

        try
        {
            var wait1 = _audioPipe.WaitForConnectionAsync(ct);
            if (_separateTracks && _micPipe != null)
            {
                var wait2 = _micPipe.WaitForConnectionAsync(ct);
                Task.WhenAll(wait1, wait2).GetAwaiter().GetResult();
            }
            else
            {
                wait1.GetAwaiter().GetResult();
            }
        }
        catch
        {
            return;
        }

        // 20ms chunks at 48kHz stereo = 48000 * 2 * 0.02 = 1920 samples
        const int samplesPerChunk = 1920;
        float[] sysBuf = new float[samplesPerChunk];
        float[] micBuf = new float[samplesPerChunk];
        byte[] outPcm = new byte[samplesPerChunk * 2]; // 16-bit
        byte[] outMicPcm = _separateTracks ? new byte[samplesPerChunk * 2] : Array.Empty<byte>();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        long tick = 0;

        while (!ct.IsCancellationRequested && _audioPipe.IsConnected)
        {
            if (_isPaused)
            {
                Thread.Sleep(20);
                sw.Restart();
                tick = 0;
                continue;
            }

            Array.Clear(sysBuf);
            Array.Clear(micBuf);

            if (_enableSystem && _loopbackSampleProvider != null && _loopbackBuffer != null && _loopbackBuffer.BufferedBytes > 0)
            {
                _loopbackSampleProvider.Read(sysBuf, 0, samplesPerChunk);
            }

            if (_enableMic && !_isMicMuted && _micSampleProvider != null && _micBuffer != null && _micBuffer.BufferedBytes > 0)
            {
                _micSampleProvider.Read(micBuf, 0, samplesPerChunk);
            }

            if (_separateTracks && _micPipe != null && _micPipe.IsConnected)
            {
                for (int i = 0; i < samplesPerChunk; i++)
                {
                    short sSys = (short)(Math.Clamp(sysBuf[i] * _systemVolume, -1f, 1f) * short.MaxValue);
                    outPcm[i * 2] = (byte)(sSys & 0xFF);
                    outPcm[i * 2 + 1] = (byte)((sSys >> 8) & 0xFF);

                    short sMic = (short)(Math.Clamp(micBuf[i] * _micVolume, -1f, 1f) * short.MaxValue);
                    outMicPcm[i * 2] = (byte)(sMic & 0xFF);
                    outMicPcm[i * 2 + 1] = (byte)((sMic >> 8) & 0xFF);
                }

                try
                {
                    _audioPipe.Write(outPcm, 0, outPcm.Length);
                    _micPipe.Write(outMicPcm, 0, outMicPcm.Length);
                }
                catch { break; }
            }
            else
            {
                for (int i = 0; i < samplesPerChunk; i++)
                {
                    float mixed = (sysBuf[i] * _systemVolume) + (micBuf[i] * _micVolume);
                    mixed = Math.Clamp(mixed, -1.0f, 1.0f);
                    short s16 = (short)(mixed * short.MaxValue);
                    outPcm[i * 2] = (byte)(s16 & 0xFF);
                    outPcm[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
                }

                try
                {
                    _audioPipe.Write(outPcm, 0, outPcm.Length);
                }
                catch { break; }
            }

            tick++;
            double targetMs = tick * 20.0;
            double waitMs = targetMs - sw.Elapsed.TotalMilliseconds;
            if (waitMs > 1)
            {
                Thread.Sleep((int)waitMs);
            }
        }
    }

    private static ISampleProvider ToStereo48k(IWaveProvider source)
    {
        ISampleProvider sample = source.ToSampleProvider();
        if (sample.WaveFormat.Channels == 1)
        {
            sample = new MonoToStereoSampleProvider(sample);
        }
        else if (sample.WaveFormat.Channels > 2)
        {
            var mux = new MultiplexingSampleProvider(new[] { sample }, 2);
            mux.ConnectInputToOutput(0, 0);
            mux.ConnectInputToOutput(1, 1);
            sample = mux;
        }

        if (sample.WaveFormat.SampleRate != 48000)
        {
            sample = new WdlResamplingSampleProvider(sample, 48000);
        }

        return sample;
    }

    private static float ComputePeak(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        float max = 0f;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            for (int i = 0; i + 3 < bytesRecorded; i += 4)
            {
                float sample = Math.Abs(BitConverter.ToSingle(buffer, i));
                if (sample > max) max = sample;
            }
        }
        else if (format.BitsPerSample == 16)
        {
            for (int i = 0; i + 1 < bytesRecorded; i += 2)
            {
                float sample = Math.Abs(BitConverter.ToInt16(buffer, i) / 32768f);
                if (sample > max) max = sample;
            }
        }
        return max;
    }

    public void Dispose()
    {
        StopMonitoring();
    }
}
