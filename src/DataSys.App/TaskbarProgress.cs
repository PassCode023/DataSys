using System.Runtime.InteropServices;

namespace DataSys.App;

/// <summary>
/// Windows 任务栏进度（ITaskbarList3）：窗口任务栏按钮上显示同步进度条。
/// 状态优先级：同步中(NORMAL) &gt; 异常(ERROR,红) &gt; 暂停(PAUSED,黄) &gt; 清除。
/// </summary>
public static class TaskbarProgress
{
    private const int TbpFlagNoProgress = 0x0;
    private const int TbpFlagIndeterminate = 0x1;
    private const int TbpFlagNormal = 0x2;
    private const int TbpFlagError = 0x4;
    private const int TbpFlagPaused = 0x8;

    private static ITaskbarList3? _taskbar;

    public static void SetState(IntPtr window, TaskbarProgressState state) =>
        Call(t => t.SetProgressState(window, state switch
        {
            TaskbarProgressState.Normal => TbpFlagNormal,
            TaskbarProgressState.Error => TbpFlagError,
            TaskbarProgressState.Paused => TbpFlagPaused,
            TaskbarProgressState.Indeterminate => TbpFlagIndeterminate,
            _ => TbpFlagNoProgress,
        }));

    public static void SetValue(IntPtr window, int completed, int total)
    {
        if (total <= 0) return;
        Call(t => t.SetProgressValue(window, Math.Clamp(completed, 0, total), total));
    }

    private static void Call(Action<ITaskbarList3> action)
    {
        try
        {
            _taskbar ??= (ITaskbarList3)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-970A-00A0C91EBB8B"))!);   // CLSID_TaskbarList
            action(_taskbar);
        }
        catch
        {
            // 旧系统/DWM 不可用时静默跳过，不影响主流程
        }
    }
}

public enum TaskbarProgressState
{
    NoProgress,
    Indeterminate,
    Normal,
    Error,
    Paused,
}

[ComImport]
[Guid("ea1afb91-9e28-4b86-90cd-d5aa8e6d4c5d")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ITaskbarList3
{
    // ITaskbarList
    void HrInit();
    void AddTab(IntPtr hwnd);
    void DeleteTab(IntPtr hwnd);
    void ActivateTab(IntPtr hwnd);
    void SetActiveAlt(IntPtr hwnd);

    // ITaskbarList2
    void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);

    // ITaskbarList3
    void SetProgressValue(IntPtr hwnd, int ullCompleted, int ullTotal);
    void SetProgressState(IntPtr hwnd, int tbpFlags);
}
