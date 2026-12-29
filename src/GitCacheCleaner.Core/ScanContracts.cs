namespace GitCacheCleaner.Core;

/// <summary>
/// 仅识别审计范围内的外部工具。
/// </summary>
public enum ToolKind
{
    /// <summary>
    /// 原生仓库查询。
    /// </summary>
    Git,

    /// <summary>
    /// 大文件媒体查询。
    /// </summary>
    GitLfs,

    /// <summary>
    /// 可选历史统计。
    /// </summary>
    GitSizer,
}

/// <summary>
/// 一项能力对应一条探测证据，仅凭版本不能启用。
/// </summary>
/// <param name="Tool">被检查的工具。</param>
/// <param name="Executable">程序绝对路径与实体身份。</param>
/// <param name="Version">未获取版本时为空。</param>
/// <param name="Feature">待验证的能力标识。</param>
/// <param name="Verified">本次是否已证实能力可用。</param>
/// <param name="Evidence">验证依据或不可用原因。</param>
/// <param name="CheckedAt">带偏移的核查时刻。</param>
public sealed record ToolCapability(
    ToolKind Tool,
    StorageLocation Executable,
    string? Version,
    string Feature,
    bool Verified,
    string Evidence,
    DateTimeOffset CheckedAt
);

/// <summary>
/// 风险影响的操作范围。
/// </summary>
public enum RepositoryAction
{
    /// <summary>
    /// 离线分析。
    /// </summary>
    Analyze,

    /// <summary>
    /// 保留对象的压缩。
    /// </summary>
    Compact,

    /// <summary>
    /// 按期限回收。
    /// </summary>
    Expire,

    /// <summary>
    /// 本地 LFS 回收。
    /// </summary>
    PruneLfs,
}

/// <summary>
/// 根据结构化原因和动作判断阻断，展示文本不参与决策。
/// </summary>
/// <param name="Code">稳定原因码。</param>
/// <param name="Scope">受影响的仓库、工作树或目录。</param>
/// <param name="Evidence">已脱敏的诊断依据。</param>
/// <param name="Actions">受影响的操作。</param>
/// <param name="Blocks">是否阻断这些操作。</param>
/// <param name="Recommendation">建议采取的措施。</param>
public sealed record Diagnostic(
    string Code,
    string Scope,
    string Evidence,
    IReadOnlyList<RepositoryAction> Actions,
    bool Blocks,
    string Recommendation
);

/// <summary>
/// 进度所处阶段。
/// </summary>
public enum ScanStage
{
    /// <summary>
    /// 枚举候选。
    /// </summary>
    Discovery,

    /// <summary>
    /// 解析真实存储。
    /// </summary>
    Identification,

    /// <summary>
    /// 采集空间。
    /// </summary>
    Measurement,

    /// <summary>
    /// 核查风险。
    /// </summary>
    Diagnosis,

    /// <summary>
    /// 本轮派发完成。
    /// </summary>
    Completed,

    /// <summary>
    /// 保留已有结果，范围不完整。
    /// </summary>
    Cancelled,
}

/// <summary>
/// 用扫描标识隔离刷新前后的进度事件。
/// </summary>
/// <param name="ScanId">本轮唯一标识。</param>
/// <param name="Stage">当前阶段。</param>
/// <param name="Processed">已处理的候选数量。</param>
/// <param name="Total">仍在发现时可为空。</param>
/// <param name="Timestamp">带偏移的事件时间。</param>
public sealed record ScanProgress(
    Guid ScanId,
    ScanStage Stage,
    long Processed,
    long? Total,
    DateTimeOffset Timestamp
);

/// <summary>
/// 单个候选的离线结果，失败的候选也保留诊断。
/// </summary>
/// <param name="ScanId">所属扫描轮次。</param>
/// <param name="CandidatePath">用户选择范围内的候选路径。</param>
/// <param name="Repository">无法解析仓库时为空。</param>
/// <param name="Worktrees">已识别的独立工作树。</param>
/// <param name="Measurements">含缺失占位的分类计量。</param>
/// <param name="Diagnostics">诊断和范围限制。</param>
/// <param name="Coverage">本候选的采集完整性。</param>
public sealed record RepositoryScan(
    Guid ScanId,
    string CandidatePath,
    RepositoryIdentity? Repository,
    IReadOnlyList<Worktree> Worktrees,
    IReadOnlyList<Measurement> Measurements,
    IReadOnlyList<Diagnostic> Diagnostics,
    Completeness Coverage
);

/// <summary>
/// 面向调用方的只读扫描入口，不接受可执行命令。
/// </summary>
public interface IRepositoryScanner
{
    #region 仓库扫描
    /// <summary>
    /// 按本轮范围逐项返回结果，取消后已有结果只代表已采集范围。
    /// </summary>
    /// <param name="scanId">本轮扫描标识。</param>
    /// <param name="roots">用户选择的本地根目录。</param>
    /// <param name="exclusions">排除路径。</param>
    /// <param name="progress">接收同一轮的进度。</param>
    /// <param name="cancellationToken">停止后续读取。</param>
    /// <returns>按完成顺序产生的候选结果。</returns>
    IAsyncEnumerable<RepositoryScan> ScanAsync(
        Guid scanId,
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        IProgress<ScanProgress> progress,
        CancellationToken cancellationToken
    );
    #endregion
}

/// <summary>
/// 为离线扫描提供只读能力，不暴露任意进程入口。
/// </summary>
public interface IRepositoryReader
{
    #region 仓库读取
    /// <summary>
    /// 解析已通过信任检查的候选仓库。
    /// </summary>
    /// <param name="path">已获准读取的本地路径。</param>
    /// <param name="cancellationToken">取消本次解析。</param>
    /// <returns>解析成功时返回仓库身份，否则为空。</returns>
    Task<RepositoryIdentity?> IdentifyAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// 枚举当前仓库登记的工作树。
    /// </summary>
    /// <param name="repository">待检查的仓库。</param>
    /// <param name="cancellationToken">取消枚举。</param>
    /// <returns>裸库不虚构工作区。</returns>
    Task<IReadOnlyList<Worktree>> GetWorktreesAsync(
        RepositoryIdentity repository,
        CancellationToken cancellationToken
    );
    #endregion
}

/// <summary>
/// 为仓库及其工作树提供可独立核验的空间分项。
/// </summary>
public interface IStorageMeter
{
    #region 空间计量
    /// <summary>
    /// 按互斥范围采集，缺失项必须显式返回未知。
    /// </summary>
    /// <param name="repository">已核实的仓库。</param>
    /// <param name="worktrees">该仓库的工作树。</param>
    /// <param name="cancellationToken">取消采集。</param>
    /// <returns>同一轮次的空间分类明细。</returns>
    Task<IReadOnlyList<Measurement>> MeasureAsync(
        RepositoryIdentity repository,
        IReadOnlyList<Worktree> worktrees,
        CancellationToken cancellationToken
    );
    #endregion
}
