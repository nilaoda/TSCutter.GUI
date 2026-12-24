namespace TSCutter.GUI.Models.Editing;

/// <summary>勾选了多个片段时，导出按钮写出文件的方式。</summary>
public enum ClipOutputMode
{
    /// <summary>按时间顺序合并为一个文件。</summary>
    Merge,
    /// <summary>每个片段一个文件。</summary>
    Separate,
    /// <summary>名称相同的片段合并为一个文件，没有名称的片段各一个文件。</summary>
    ByName
}
