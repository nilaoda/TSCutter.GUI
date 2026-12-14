using Xunit;
using TSCutter.GUI.Models.TransportStream.Analysis;
using TSCutter.GUI.Utils.TransportStream.Packets;

namespace TSCutter.GUI.Tests.TransportStream.Processing;

public sealed class TsEsExtractorServiceTests
{
    [Theory]
    [InlineData(TsStreamTypes.H264, null, ".h264")]
    [InlineData(TsStreamTypes.Hevc, null, ".h265")]
    [InlineData(TsStreamTypes.Aac, null, ".aac")]
    [InlineData(TsStreamTypes.AacLatm, null, ".latm")]
    [InlineData(TsStreamTypes.Avs3, null, ".avs3")]
    [InlineData(TsStreamTypes.Av3a, null, ".av3a")]
    [InlineData(TsStreamTypes.Mpeg1Audio, TsMpegAudioLayer.LayerII, ".mp2")]
    public void GetFileExtension_UsesResolvedCodec(
        byte streamType, TsMpegAudioLayer? layer, string expected)
    {
        Assert.Equal(expected, TsElementaryStreamUtil.GetFileExtension(streamType, layer));
    }
}
