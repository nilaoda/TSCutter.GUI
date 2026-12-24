using System.Threading.Tasks;

namespace TSCutter.GUI.Utils.Application;

/// <summary>打开系统的文件或文件夹对话框之前需要先做准备的窗口。</summary>
public interface IPickerOwner
{
    /// <summary>在对话框出现之前完成准备。</summary>
    Task PrepareForPickerAsync();
}
