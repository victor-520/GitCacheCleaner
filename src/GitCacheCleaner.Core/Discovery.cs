namespace GitCacheCleaner.Core;

/// <summary>
/// 仅描述目录项提供的线索，仓库身份仍待核验
/// </summary>
public enum CandidateKind
{
    /// <summary>
    /// 工作区含 .git 目录
    /// </summary>
    GitDirectory,

    /// <summary>
    /// .git 文件可能属于子模块、关联工作树或分离的管理目录
    /// </summary>
    GitFile,

    /// <summary>
    /// 同级存在 HEAD 文件、objects 和 refs 目录
    /// </summary>
    Bare,
}

/// <summary>
/// 逐项报告候选或未能检查的路径
/// </summary>
/// <param name="Path">候选根或跳过的位置</param>
/// <param name="Kind">跳过时为空</param>
/// <param name="Issue">跳过原因，成功时为空</param>
public sealed record DiscoveryResult(string Path, CandidateKind? Kind, Diagnostic? Issue);

/// <summary>
/// 每轮独立控制发现进度，暂停期间仍响应取消
/// </summary>
public sealed class DiscoveryControl
{
    #region Field
    /// <summary>
    /// 仅暂停期间存在，恢复时唤醒本轮等待者
    /// </summary>
    private TaskCompletionSource? _resume;
    #endregion


    #region 暂停与恢复
    /// <summary>
    /// 从下一个目录或目录项开始暂停，重复调用保持暂停
    /// </summary>
    public void Pause() =>
        Interlocked.CompareExchange(
            ref _resume,
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            null
        );

    /// <summary>
    /// 放行等待中的枚举
    /// </summary>
    public void Resume() => Interlocked.Exchange(ref _resume, null)?.TrySetResult();

    /// <summary>
    /// 等待扫描获准继续，并处理恢复后立即再次暂停的情况
    /// </summary>
    /// <param name="token">取消本轮发现</param>
    /// <returns>允许继续读取时完成的任务</returns>
    public async ValueTask WaitAsync(CancellationToken token)
    {
        while (Volatile.Read(ref _resume) is { } gate)
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }
    #endregion
}

/// <summary>
/// 在指定范围内查找候选，不启动外部工具
/// </summary>
public interface IRepositoryDiscovery
{
    #region 候选发现
    /// <summary>
    /// 流式返回路径线索，取消时调用方只保留已收到的部分结果
    /// </summary>
    /// <param name="roots">本地绝对目录列表</param>
    /// <param name="exclusions">排除的绝对路径及其子树</param>
    /// <param name="recursive">关闭时仅检查各指定目录本身</param>
    /// <param name="control">本轮暂停和恢复信号</param>
    /// <param name="cancellationToken">终止后续枚举</param>
    /// <returns>候选与局部诊断组成的异步流</returns>
    IAsyncEnumerable<DiscoveryResult> DiscoverAsync(
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        bool recursive,
        DiscoveryControl control,
        CancellationToken cancellationToken = default
    );
    #endregion
}
