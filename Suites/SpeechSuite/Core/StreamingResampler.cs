namespace Elvi.SpeechSuite.Core;

/// <summary>
/// 流式采样率转换器：将任意 IEEE float 交错格式实时转换为 16kHz 单声道 float（移植自 Alife.Function.AIModelUtility）。
/// </summary>
public sealed class StreamingResampler
{
    private readonly double _ratio;
    private readonly int _channels;
    private double _phase;
    private float[]? _carryFrame;
    private bool _hasCarry;

    public StreamingResampler(int sampleRate, int channelCount)
    {
        if (sampleRate <= 0 || channelCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _ratio = sampleRate / 16000.0;
        _channels = channelCount;
    }

    public int Process(float[] input, int count, float[] output)
    {
        int inFrames = count / _channels;
        int outCount = 0;

        while (outCount < output.Length)
        {
            int p0 = (int)Math.Floor(_phase);
            if (p0 + 1 >= inFrames)
                break;

            float f0 = MonoAt(input, p0);
            float f1 = MonoAt(input, p0 + 1);
            double frac = _phase - p0;
            output[outCount++] = (float)(f0 + (f1 - f0) * frac);
            _phase += _ratio;
        }

        if (inFrames > 0)
        {
            _carryFrame ??= new float[_channels];
            Array.Copy(input, (inFrames - 1) * _channels, _carryFrame, 0, _channels);
            _hasCarry = true;
            _phase -= inFrames;
        }
        return outCount;
    }

    private float MonoAt(float[] input, int frameIndex)
    {
        if (frameIndex == -1)
        {
            if (!_hasCarry)
                return 0f;
            float sum = 0;
            for (int c = 0; c < _channels; c++)
                sum += _carryFrame![c];
            return sum / _channels;
        }

        int baseIndex = frameIndex * _channels;
        float s = 0;
        for (int c = 0; c < _channels; c++)
            s += input[baseIndex + c];
        return s / _channels;
    }
}
