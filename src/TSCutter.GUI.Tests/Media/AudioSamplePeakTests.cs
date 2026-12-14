using TSCutter.FFmpeg.Media;
using Xunit;

namespace TSCutter.GUI.Tests.Media;

public sealed class AudioSamplePeakTests
{
    /// <summary>损坏的浮点采样（NaN、无穷大）不计入峰值，同一段中其他采样的峰值照常得出，不会被当成静音。</summary>
    [Fact]
    public unsafe void SkipsNonFiniteFloatSamples()
    {
        float[] samples = [0.1f, float.NaN, -0.25f, float.PositiveInfinity, 0.2f, float.NegativeInfinity];
        fixed (float* data = samples)
            Assert.Equal(0.25, AudioSamplePeak.Float(data, samples.Length), 6);
        float[] broken = [float.NaN, float.NaN];
        fixed (float* data = broken)
            Assert.Equal(0, AudioSamplePeak.Float(data, broken.Length));
    }
}
