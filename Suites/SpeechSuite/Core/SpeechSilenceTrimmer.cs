using NAudio.Wave;

namespace Elvi.SpeechSuite.Core;

/// <summary>
/// 语音首尾静音裁剪与 16kHz 单声道 PCM 提取（移植自 Alife.Function.Speech.SpeechSilenceTrimmer）。
/// </summary>
public sealed class SpeechSilenceTrimmer : ISampleProvider
{
    public WaveFormat WaveFormat { get; }
    private readonly float[] _samples;
    private int _position;

    public int SampleCount => _samples.Length;
    public double DurationSeconds => WaveFormat.SampleRate > 0 && WaveFormat.Channels > 0
        ? (double)_samples.Length / (WaveFormat.SampleRate * WaveFormat.Channels)
        : 0;

    public SpeechSilenceTrimmer(ISampleProvider source, float threshold = 0.01f, float volume = 1.0f, bool trim = true)
    {
        WaveFormat = source.WaveFormat;
        List<float> allSamples = [];
        float[] tempBuffer = new float[Math.Max(1024, WaveFormat.SampleRate)];
        int read;
        while ((read = source.Read(tempBuffer, 0, tempBuffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
                allSamples.Add(tempBuffer[i]);
        }

        int start = 0;
        int end = allSamples.Count - 1;
        if (trim)
        {
            while (start < allSamples.Count && Math.Abs(allSamples[start]) <= threshold)
                start++;
            while (end > start && Math.Abs(allSamples[end]) <= threshold)
                end--;
        }

        if (allSamples.Count > 0 && start <= end)
        {
            int length = end - start + 1;
            _samples = new float[length];
            allSamples.CopyTo(start, _samples, 0, length);
            if (Math.Abs(volume - 1.0f) > 0.001f)
            {
                float v = Math.Clamp(volume, 0f, 1.5f);
                for (int i = 0; i < _samples.Length; i++)
                    _samples[i] = Math.Clamp(_samples[i] * v, -1.0f, 1.0f);
            }
        }
        else
        {
            _samples = [];
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int available = _samples.Length - _position;
        int toCopy = Math.Min(available, count);
        if (toCopy > 0)
        {
            _samples.AsSpan(_position, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            _position += toCopy;
        }
        return toCopy;
    }

    public float[] GetMono16KPcm()
    {
        if (_samples.Length == 0)
            return [];

        if (WaveFormat.SampleRate == 16000 && WaveFormat.Channels == 1)
            return _samples;

        float[] output = new float[
            checked((int)Math.Ceiling(_samples.Length * 16000.0 / (WaveFormat.SampleRate * WaveFormat.Channels))) + 2];
        StreamingResampler resampler = new(WaveFormat.SampleRate, WaveFormat.Channels);
        int count = resampler.Process(_samples, _samples.Length, output);
        Array.Resize(ref output, count);
        return output;
    }
}
