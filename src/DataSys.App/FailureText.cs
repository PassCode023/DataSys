using DataSys.Core.Exec;

namespace DataSys.App;

/// <summary>
/// 面向用户的失败提示文案（弹窗、标签共用）：标题 + 直白中文原因。
/// 给用户看的异常一律走这里，不再各自拼 ex.Message（会把系统英文原文直接摆到界面上）。
/// </summary>
internal static class FailureText
{
    internal static string Notice(string headline, Exception ex)
        => $"{headline}：{SyncExecutor.DescribeFailure(ex)}";
}
