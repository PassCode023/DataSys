namespace DataSys.App;

/// <summary>失败气泡的去重与节流（v2.0.0 S1-c 从 TrayContext 提取为可测单元）：
/// 同一失败集合反复重试不重复弹（签名去重，v1.7.6 语义不变）；不同失败 30 秒内只弹第一条；
/// 空签名（全部恢复）清空状态，新失败重新获得告警资格。时钟可注入（测试用）。</summary>
internal sealed class BalloonThrottler
{
    private static readonly TimeSpan Throttle = TimeSpan.FromSeconds(30);
    private readonly Func<DateTime> _utcNow;
    private DateTime _lastUtc = DateTime.MinValue;
    private string? _lastSignature;

    public BalloonThrottler(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    /// <summary>是否应当弹这条气泡（内部已记录状态，调用方弹完无需回调）。</summary>
    public bool ShouldShow(string signature)
    {
        if (signature.Length == 0) { _lastSignature = null; return false; }
        if (signature == _lastSignature) return false;
        var now = _utcNow();
        if (now - _lastUtc < Throttle) return false;
        _lastUtc = now;
        _lastSignature = signature;
        return true;
    }
}
