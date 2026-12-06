namespace TSCutter.Core.Editing;

// TS 按 PID 恢复轨道；其他容器按流索引恢复，并校验流 ID。
public sealed record PreviewStreamSelection(int StreamIndex, int StreamId, int? ProgramId);
