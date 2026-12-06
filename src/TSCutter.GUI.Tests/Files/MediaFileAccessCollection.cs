using Xunit;

namespace TSCutter.GUI.Tests.Files;

/// <summary>会临时替换进程级媒体读写规则的测试，不与其他测试并行。</summary>
[CollectionDefinition("Media file access", DisableParallelization = true)]
public sealed class MediaFileAccessCollection;
