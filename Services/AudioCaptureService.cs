using System.Buffers;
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
    private const int ChunkSamples = 800; // 50ms at 16kHz for lower local capture latency
    private const double SystemSilenceRmsThreshold = 0.0010; // Digital loopback is exact 0 when silent
    private const double MicSilenceRmsThreshold = 0.0030; // Filters room/fan/mic static hiss to save tokens
    private const int SilenceTailChunks = 24; // 1.2s of trailing silence (24 * 50ms)
    private const int PreRollChunks = 2; // 100ms pre-roll so soft initial consonants are never clipped

    private WasapiLoopbackCapture? _loopback;
    private WasapiCapture? _mic;
    private readonly List<short> _sysBuffer = new(ChunkSamples * 8);
    private readonly List<short> _micBuffer = new(ChunkSamples * 8);
    private readonly short[] _emitChunk = new short[ChunkSamples];
    private readonly Queue<byte[]> _preRoll = new(PreRollChunks + 1);
    private readonly object _lock = new();
    private int _silentChunksCount = SilenceTailChunks + 1;
    private double _activeSilenceThreshold = SystemSilenceRmsThreshold;
    private bool _running;

    public event Action<byte[], double>? PcmChunkReady;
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
        _activeSilenceThreshold = useMic ? MicSilenceRmsThreshold : SystemSilenceRmsThreshold;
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
                    _mic = new WasapiCapture(micDev, useEventSync: true, audioBufferMillisecondsLength: 40);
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
        int frames;
        float[]? mono = null;
        short[]? resampled = null;

        try
        {
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                int frameBytes = 4 * channels;
                frames = bytesRecorded / frameBytes;
                if (frames <= 0) return;
                mono = ArrayPool<float>.Shared.Rent(frames);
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
                frames = bytesRecorded / frameBytes;
                if (frames <= 0) return;
                mono = ArrayPool<float>.Shared.Rent(frames);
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
                frames = bytesRecorded / frameBytes;
                if (frames <= 0) return;
                mono = ArrayPool<float>.Shared.Rent(frames);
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
                frames = bytesRecorded / frameBytes;
                if (frames <= 0) return;
                mono = ArrayPool<float>.Shared.Rent(frames);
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

            int outLen;
            if (fmt.SampleRate == TargetSampleRate)
            {
                outLen = frames;
                resampled = ArrayPool<short>.Shared.Rent(outLen);
                for (int i = 0; i < outLen; i++)
                    resampled[i] = FloatToInt16(mono[i]);
            }
            else
            {
                double ratio = (double)fmt.SampleRate / TargetSampleRate;
                outLen = Math.Max(1, (int)Math.Round(frames / ratio));
                resampled = ArrayPool<short>.Shared.Rent(outLen);
                for (int i = 0; i < outLen; i++)
                {
                    double srcIdx = i * ratio;
                    int idx0 = Math.Min((int)srcIdx, frames - 1);
                    int idx1 = Math.Min(idx0 + 1, frames - 1);
                    double frac = srcIdx - idx0;
                    float sample = (float)(mono[idx0] * (1.0 - frac) + mono[idx1] * frac);
                    resampled[i] = FloatToInt16(sample);
                }
            }

            lock (_lock)
            {
                for (int i = 0; i < outLen; i++)
                    targetList.Add(resampled[i]);

                if (targetList.Count > ChunkSamples * 20)
                    targetList.RemoveRange(0, targetList.Count - ChunkSamples * 10);

                if (emitDirectly)
                {
                    while (targetList.Count >= ChunkSamples)
                    {
                        targetList.CopyTo(0, _emitChunk, 0, ChunkSamples);
                        targetList.RemoveRange(0, ChunkSamples);
                        EmitWithSilenceGate(_emitChunk);
                    }
                }
            }
        }
        finally
        {
            if (mono != null) ArrayPool<float>.Shared.Return(mono);
            if (resampled != null) ArrayPool<short>.Shared.Return(resampled);
        }
    }

    private void FlushMixedChunks()
    {
        lock (_lock)
        {
            while (_micBuffer.Count >= ChunkSamples)
            {
                bool hasSys = _sysBuffer.Count >= ChunkSamples;
                for (int i = 0; i < ChunkSamples; i++)
                {
                    int val = _micBuffer[i];
                    if (hasSys) val += _sysBuffer[i];
                    _emitChunk[i] = (short)Math.Clamp(val, short.MinValue, short.MaxValue);
                }
                _micBuffer.RemoveRange(0, ChunkSamples);
                if (hasSys) _sysBuffer.RemoveRange(0, ChunkSamples);
                EmitWithSilenceGate(_emitChunk);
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

        if (rms >= _activeSilenceThreshold)
        {
            if (_silentChunksCount > SilenceTailChunks && _preRoll.Count > 0)
            {
                // Flush 100ms pre-roll immediately on voice onset so initial soft consonants aren't clipped
                while (_preRoll.Count > 0)
                    PcmChunkReady?.Invoke(_preRoll.Dequeue(), rms);
            }
            _silentChunksCount = 0;
        }
        else
        {
            _silentChunksCount++;
            if (_silentChunksCount > SilenceTailChunks)
            {
                var pre = new byte[samples.Length * 2];
                Buffer.BlockCopy(samples, 0, pre, 0, pre.Length);
                _preRoll.Enqueue(pre);
                while (_preRoll.Count > PreRollChunks)
                    _preRoll.Dequeue();
                return;
            }
        }

        var bytes = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        PcmChunkReady?.Invoke(bytes, rms);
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
            _preRoll.Clear();
        }
    }

    public void Dispose() => Stop();
}
