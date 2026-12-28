using SkiaSharp;
using TSCutter.GUI.Rendering.Gpu;
using Xunit;

namespace TSCutter.GUI.Tests.Preview;

public sealed class VideoColorShaderTests
{
    // 创建着色器时调用 SkiaSharp 的非公开重载；升级 SkiaSharp 后签名有变化时，这里先于播放失败。
    [Fact]
    public void CreatesTheVideoShaderWithoutAllChildren()
    {
        var uniforms = new SKRuntimeEffectUniforms(VideoColorShader.Effect) { ["validation"] = 1f };
        using var child = SKShader.CreateColor(SKColors.Red);
        var children = new SKRuntimeEffectChildren(VideoColorShader.Effect) { ["planeY"] = child };
        using var first = VideoColorShader.CreateShader(VideoColorShader.Effect, uniforms, children);
        // 参数对象可重复使用，每次创建的着色器各自持有内容。
        uniforms["validation"] = 0f;
        using var second = VideoColorShader.CreateShader(VideoColorShader.Effect, uniforms, children);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.Handle, second.Handle);
    }
}
