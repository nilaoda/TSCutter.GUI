using Xunit;
using TSCutter.GUI.Utils.Files;

namespace TSCutter.GUI.Tests.TransportStream.Processing;

public sealed class TsBinaryMergeServiceTests
{
    [Theory]
    [InlineData("1.ts", "2.ts", -1)]
    [InlineData("2.ts", "10.ts", -1)]
    [InlineData("segment09.ts", "segment10.ts", -1)]
    [InlineData("part100.ts", "part20.ts", 1)]
    public void NaturalComparerUsesNumericFileNameSegments(
        string left,
        string right,
        int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(
            NaturalStringComparer.Instance.Compare(left, right)));
    }
}
