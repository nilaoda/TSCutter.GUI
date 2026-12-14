using FFmpeg.AutoGen.Abstractions;
using TSCutter.GUI.Utils.Application;

namespace TSCutter.GUI.Models.Editing;

/// <summary>导出轨道在界面中的说明（使用当前界面语言）。</summary>
internal static class ExportTrackText
{
    extension(RemuxExportTrack track)
    {
        public string Description => track.Describe($"#{track.Index}");

        /// <summary>轨道说明，以 <paramref name="head"/>（流序号或 PID）开头。</summary>
        public string Describe(string head)
        {
            var strings = LocalizationManager.Instance;
            var kind = track.Type switch
            {
                AVMediaType.AVMEDIA_TYPE_VIDEO when (track.Disposition & 1024) != 0 => strings.String_RemuxExport_Cover,
                AVMediaType.AVMEDIA_TYPE_VIDEO => strings.String_TsRemux_Role_Video,
                AVMediaType.AVMEDIA_TYPE_AUDIO => strings.String_TsRemux_Role_Audio,
                AVMediaType.AVMEDIA_TYPE_SUBTITLE => strings.String_TsRemux_Role_Subtitle,
                AVMediaType.AVMEDIA_TYPE_ATTACHMENT => strings.String_RemuxExport_Attachment,
                _ => strings.String_RemuxExport_Data
            };
            return $"{head} · {kind} · {track.Codec} {track.Language} {track.Title}".TrimEnd() +
                ((track.Disposition & 1) != 0 ? " · " + strings.String_RemuxExport_Default : "") +
                ((track.Disposition & 64) != 0 ? " · " + strings.String_RemuxExport_Forced : "");
        }
    }

    extension(TsExportTrack track)
    {
        public string Description => track.Track.Describe($"PID 0x{track.Pid:X4}");
    }
}
