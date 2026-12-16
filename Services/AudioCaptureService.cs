using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GeminiLiveSubtitles.Services;

public record MicDeviceItem(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class AudioCaptureService : IDisposable
{
    private const int TargetSampleRate = 16000;
    private const int ChunkSamples = 1600; // 100ms at 16kHz
    private const double SilenceRmsThreshold = 0.0008;
    private const int SilenceTailChunks = 25; // 2.5s of trailing silence

    private WasapiLoopbackCapture? _loopback;
    private WasapiCapture? _mic;
    private readonly List<short> _sysBuffer = new(ChunkSamples * 4);
    private readonly List<short> _micBuffer = new(ChunkSamples * 4);
    private readonly object _lock = new();
    private int _silentChunksCount = SilenceTailChunks + 1;
    private bool _running;

    public event Action<byte[]>? PcmChunkReady;
    public event Action<double>? AudioLevelChanged;
    public event Action<string>? ErrorOccurred;

    public static List<MicDeviceItem> GetActiveMicrophones()
    {
        var list = new List<MicDeviceItem> { new("", "系统默认麦克风") };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var dev in devices)
            {
                list.Add(new MicDeviceItem(dev.ID, dev.FriendlyName));
                dev.Dispose();
            }
        }
        catch { }
        return list;
    }

    public static MMDevice? ResolveMicDevice(string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    var dev = enumerator.GetDevice(deviceId);
                    if (dev.State == DeviceState.Active) return dev;
                    dev.Dispose();
                }
                catch { }
            }
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <param name="audioSource">"system", "mic", or "both"</param>
    public void Start(string audioSource, string? micDeviceId = null)
    {
        Stop();
        _running = true;
        _silentChunksCount = SilenceTailChunks + 1;

        bool useSys = audioSource is "system" or "both";
        bool useMic = audioSource is "mic" or "both";
        bool micActive = false;

        if (useMic)
        {
            try
            {
                var micDev = ResolveMicDevice(micDeviceId);
                if (micDev == null)
                {
                    ErrorOccurred?.Invoke("未找到可用麦克风设备，请在设置中检查。");
                    if (!useSys) { Stop(); return; }
                }
                else
                {
                    _mic = new WasapiCapture(micDev, useEventSync: true, audioBufferMillisecondsLength: 100);
                    var micFmt = _mic.WaveFormat;
                    _mic.DataAvailable += (_, e) =>
                    {
                        if (!_running || e.BytesRecorded <= 0) return;
                        ProcessInputBuffer(e.Buffer, e.BytesRecorded, micFmt, _micBuffer, emitDirectly: !useSys);
                        if (useSys)
                            FlushMixedChunks();
                    };
                    _mic.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception != null && _running)
                            ErrorOccurred?.Invoke($"麦克风捕获中断: {e.Exception.Message}");
                    };
                    _mic.StartRecording();
                    micActive = true;
                }
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"麦克风启动失败: {ex.Message}");
                if (!useSys) { Stop(); return; }
            }
        }

        if (useSys)
        {
            try
            {
                _loopback = new WasapiLoopbackCapture();
                var sysFmt = _loopback.WaveFormat;
                _loopback.DataAvailable += (_, e) =>
                {
                    if (!_running || e.BytesRecorded <= 0) return;
                    ProcessInputBuffer(e.Buffer, e.BytesRecorded, sysFmt, _sysBuffer, emitDirectly: !micActive);
                };
                _loopback.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null && _running)
                        ErrorOccurred?.Invoke($"系统音频捕获中断: {e.Exception.Message}");
                };
                _loopback.StartRecording();
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"无法启动系统声音捕获: {ex.Message}");
                if (!micActive) { Stop(); return; }
            }
        }
    }

    private void ProcessInputBuffer(byte[] buffer, int bytesRecorded, WaveFormat fmt, List<short> targetList, bool emitDirectly)
    {
        int channels = Math.Max(1, fmt.Channels);
        float[] mono;

        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            int frameBytes = 4 * channels;
            int frames = bytesRecorded / frameBytes;
            mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                int offset = i * frameBytes;
                for (int ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToSingle(buffer, offset + ch * 4);
                mono[i] = sum / channels;
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            int frameBytes = 2 * channels;
            int frames = bytesRecorded / frameBytes;
            mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                int offset = i * frameBytes;
                for (int ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToInt16(buffer, offset + ch * 2) / 32768f;
                mono[i] = sum / channels;
            }
        }
        else if (fmt.BitsPerSample == 24)
        {
            int frameBytes = 3 * channels;
            int frames = bytesRecorded / frameBytes;
            mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                int offset = i * frameBytes;
                for (int ch = 0; ch < channels; ch++)
                {
                    int o = offset + ch * 3;
                    int sample = (buffer[o] << 8) | (buffer[o + 1] << 16) | (buffer[o + 2] << 24);
                    sum += sample / 2147483648f;
                }
                mono[i] = sum / channels;
            }
        }
        else if (fmt.BitsPerSample == 32 && fmt.Encoding == WaveFormatEncoding.Pcm)
        {
            int frameBytes = 4 * channels;
            int frames = bytesRecorded / frameBytes;
            mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float sum = 0;
                int offset = i * frameBytes;
                for (int ch = 0; ch < channels; ch++)
                    sum += BitConverter.ToInt32(buffer, offset + ch * 4) / 2147483648f;
                mono[i] = sum / channels;
            }
        }
        else
        {
            return;
        }

        if (mono.Length == 0) return;

        short[] resampled;
        if (fmt.SampleRate == TargetSampleRate)
        {
            resampled = new short[mono.Length];
            for (int i = 0; i < mono.Length; i++)
                resampled[i] = FloatToInt16(mono[i]);
        }
        else
        {
            double ratio = (double)fmt.SampleRate / TargetSampleRate;
            int outLen = Math.Max(1, (int)Math.Round(mono.Length / ratio));
            resampled = new short[outLen];
            for (int i = 0; i < outLen; i++)
            {
                double srcIdx = i * ratio;
                int idx0 = Math.Min((int)srcIdx, mono.Length - 1);
                int idx1 = Math.Min(idx0 + 1, mono.Length - 1);
                double frac = srcIdx - idx0;
                float sample = (float)(mono[idx0] * (1.0 - frac) + mono[idx1] * frac);
                resampled[i] = FloatToInt16(sample);
            }
        }

        lock (_lock)
        {
            targetList.AddRange(resampled);
            if (targetList.Count > ChunkSamples * 20)
                targetList.RemoveRange(0, targetList.Count - ChunkSamples * 10);

            if (emitDirectly)
            {
                while (targetList.Count >= ChunkSamples)
                {
                    var chunk = new short[ChunkSamples];
                    targetList.CopyTo(0, chunk, 0, ChunkSamples);
                    targetList.RemoveRange(0, ChunkSamples);
                    EmitWithSilenceGate(chunk);
                }
            }
        }
    }

    private void FlushMixedChunks()
    {
        lock (_lock)
        {
            while (_micBuffer.Count >= ChunkSamples)
            {
                var mixed = new short[ChunkSamples];
                bool hasSys = _sysBuffer.Count >= ChunkSamples;
                for (int i = 0; i < ChunkSamples; i++)
                {
                    int val = _micBuffer[i];
                    if (hasSys) val += _sysBuffer[i];
                    mixed[i] = (short)Math.Clamp(val, short.MinValue, short.MaxValue);
                }
                _micBuffer.RemoveRange(0, ChunkSamples);
                if (hasSys) _sysBuffer.RemoveRange(0, ChunkSamples);
                EmitWithSilenceGate(mixed);
            }
        }
    }

    private void EmitWithSilenceGate(short[] samples)
    {
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double norm = samples[i] / 32768.0;
            sumSq += norm * norm;
        }
        double rms = Math.Sqrt(sumSq / samples.Length);
        AudioLevelChanged?.Invoke(rms);

        if (rms >= SilenceRmsThreshold)
        {
            _silentChunksCount = 0;
        }
        else
        {
            _silentChunksCount++;
            if (_silentChunksCount > SilenceTailChunks)
                return;
        }

        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        PcmChunkReady?.Invoke(bytes);
    }

    private static short FloatToInt16(float sample)
    {
        float clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)(clamped * 32767f);
    }

    public void Stop()
    {
        _running = false;
        try { _loopback?.StopRecording(); } catch { }
        try { _loopback?.Dispose(); } catch { }
        _loopback = null;

        try { _mic?.StopRecording(); } catch { }
        try { _mic?.Dispose(); } catch { }
        _mic = null;

        lock (_lock)
        {
            _sysBuffer.Clear();
            _micBuffer.Clear();
        }
    }

    public void Dispose() => Stop();
}
