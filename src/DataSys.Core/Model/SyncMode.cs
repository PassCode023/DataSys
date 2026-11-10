namespace DataSys.Core.Model;

/// <summary>同步模式。ToLocal = 远程→本地单向；ToRemote = 本地→远程单向。</summary>
public enum SyncMode
{
    Bidirectional,
    ToLocal,
    ToRemote,
}

public enum ActionKind
{
    /// <summary>把本地条目复制到远程（覆盖）。</summary>
    CopyToRemote,

    /// <summary>把远程条目复制到本地（覆盖）。</summary>
    CopyToLocal,

    /// <summary>删除远程条目。</summary>
    DeleteRemote,

    /// <summary>删除本地条目。</summary>
    DeleteLocal,

    /// <summary>冲突/单向覆盖：远程侧内容先存为冲突副本，再用本地内容覆盖远程。</summary>
    ConflictLocalWins,

    /// <summary>冲突/单向覆盖：本地侧内容先存为冲突副本，再用远程内容覆盖本地。</summary>
    ConflictRemoteWins,

    /// <summary>重命名：把远程侧 RelPath 移动为 ToPath（源端已改名，对端跟着改名而非删+重拷）。</summary>
    RenameRemote,

    /// <summary>重命名：把本地侧 RelPath 移动为 ToPath。</summary>
    RenameLocal,

    /// <summary>两端内容与元数据已一致但基线缺记/过期：只补记基线，无文件 I/O。</summary>
    MarkSynced,
}

/// <summary>一条待执行动作。Source = 复制/胜方/新名条目；删除动作 Source 为 null；重命名动作带 ToPath。</summary>
public sealed record ActionItem(ActionKind Kind, string RelPath, FileEntry? Source = null, string? ToPath = null);
