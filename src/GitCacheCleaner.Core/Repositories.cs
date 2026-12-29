namespace GitCacheCleaner.Core;

/// <summary>
/// 区分 HEAD 缺失和读取失败。
/// </summary>
public enum HeadState
{
    /// <summary>
    /// 无法确认引用状态。
    /// </summary>
    Unknown,

    /// <summary>
    /// 当前分支尚无提交。
    /// </summary>
    Unborn,

    /// <summary>
    /// HEAD 指向分支。
    /// </summary>
    Attached,

    /// <summary>
    /// HEAD 直接指向提交。
    /// </summary>
    Detached,
}

/// <summary>
/// 保留定位路径，只有已确认的实体身份能用于去重。
/// </summary>
/// <param name="Path">规范路径或待核实的候选路径。</param>
/// <param name="Id">无法确认实体时为空。</param>
public sealed record StorageLocation(string Path, StorageId? Id);

/// <summary>
/// 规范化卷标识和文件 ID 共同确定存储实体，别名路径不参与比较。
/// </summary>
public sealed record StorageId
{
    #region Prop
    /// <summary>
    /// 文件系统所在卷的稳定标识。
    /// </summary>
    public string Volume { get; }

    /// <summary>
    /// 卷内目录或文件的稳定标识。
    /// </summary>
    public string FileId { get; }
    #endregion

    #region Ctor
    /// <summary>
    /// 建立已核实的存储键，缺少任一部分时应改用未知身份。
    /// </summary>
    /// <param name="volume">规范卷标识。</param>
    /// <param name="fileId">规范卷内标识。</param>
    public StorageId(string volume, string fileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(volume);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);
        Volume = volume;
        FileId = fileId;
    }
    #endregion
}

/// <summary>
/// 使用 common-dir 实体键关联工作树，未解析的候选不合并。
/// </summary>
/// <param name="CommonDirectory">仓库键取此位置的 Id。</param>
/// <param name="Objects">实际对象库，可能位于工作区之外。</param>
/// <param name="Alternates">已发现的外部对象池。</param>
/// <param name="LfsMedia">尚未定位媒体目录时为空。</param>
/// <param name="IsBare">裸库没有工作区。</param>
/// <param name="IsShallow">为空时浅克隆状态未核实。</param>
/// <param name="IsPartialClone">为空时部分克隆状态未核实。</param>
public sealed record RepositoryIdentity(
    StorageLocation CommonDirectory,
    StorageLocation Objects,
    IReadOnlyList<StorageLocation> Alternates,
    StorageLocation? LfsMedia,
    bool IsBare,
    bool? IsShallow,
    bool? IsPartialClone
);

/// <summary>
/// 每棵工作树独立保留 HEAD、索引与工作状态。
/// </summary>
/// <param name="RepositoryKey">共享 common-dir 的实体键，未知时为空。</param>
/// <param name="Root">工作区根。</param>
/// <param name="GitDirectory">该工作树独有的 Git 管理目录。</param>
/// <param name="Index">索引文件位置。</param>
/// <param name="Head">当前 HEAD 类型。</param>
/// <param name="CommitId">可解析时的提交 ID。</param>
/// <param name="HasStagedChanges">索引是否有待提交变更，空表示未核实。</param>
/// <param name="HasUnstagedChanges">是否有未暂存修改，空表示未核实。</param>
/// <param name="HasUntrackedFiles">是否存在未跟踪文件，空表示未核实。</param>
public sealed record Worktree(
    StorageId? RepositoryKey,
    StorageLocation Root,
    StorageLocation GitDirectory,
    StorageLocation Index,
    HeadState Head,
    string? CommitId,
    bool? HasStagedChanges,
    bool? HasUnstagedChanges,
    bool? HasUntrackedFiles
);
