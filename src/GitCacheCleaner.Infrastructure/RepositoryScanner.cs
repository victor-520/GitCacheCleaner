using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 当前轮次已交付的诊断、原始对象统计及去重合计
/// </summary>
/// <param name="Progress">取消或进行中时仅代表部分范围</param>
/// <param name="Results">按交付顺序排列的详细结果</param>
public sealed record ScanSnapshot(ScanProgress Progress, IReadOnlyList<ScanDetail> Results)
{
    #region Prop
    /// <summary>
    /// 取消和未结束的扫描始终按部分范围展示
    /// </summary>
    public Completeness Coverage =>
        Progress.Stage != ScanStage.Completed
        || Results.Any(r => r.Report.Scan.Coverage != Completeness.Known)
            ? Completeness.Partial
            : Totals.Logical.Size.State;

    /// <summary>
    /// 排除未完成的范围和未知身份后只展示可证实的小计
    /// </summary>
    public StorageTotals Totals
    {
        get
        {
            var rows = Results.SelectMany(x => x.Report.Scan.Measurements);
            var missing = Results
                .Where(x => x.Report.Scan.Measurements.Count == 0)
                .Select(x => x.Report.Scan.CandidatePath);
            if (Progress.Stage != ScanStage.Completed)
                missing = missing.Append(string.Empty);
            var unknown = ByteCount.Unknown("扫描范围不完整");
            return StorageTotals.Calculate(
                rows.Concat(
                    missing.Select(path => new Measurement(
                        new(path, null),
                        StorageCategory.Metadata,
                        unknown,
                        unknown,
                        "Scan",
                        Progress.Timestamp
                    ))
                )
            );
        }
    }
    #endregion
}

/// <summary>
/// 保留可选深度分析与对象明细，避免汇总时丢失证据
/// </summary>
/// <param name="Report">本库诊断</param>
/// <param name="Fields">对象计数原始字段</param>
public sealed record ScanDetail(RiskReport Report, IReadOnlyList<ObjectField>? Fields);

/// <summary>
/// 每个实例维护一个当前轮次，异步界面投递后仍须核对扫描标识
/// </summary>
public sealed class RepositoryScanner : IRepositoryScanner
{
    #region Field
    /// <summary>
    /// 同步切换轮次及提交已消费的结果
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 跨刷新共用读取名额
    /// </summary>
    private readonly SemaphoreSlim _slots;

    /// <summary>
    /// 固定本实例的工具和分析偏好
    /// </summary>
    private readonly ScanSettings _settings;

    /// <summary>
    /// 只写结构化日志
    /// </summary>
    private readonly ScanStore _store;

    /// <summary>
    /// 按指定范围枚举候选
    /// </summary>
    private readonly IRepositoryDiscovery _discovery;

    /// <summary>
    /// 当前轮次的取消源，结束后释放
    /// </summary>
    private CancellationTokenSource? _active;

    /// <summary>
    /// 每次刷新重置暂停信号
    /// </summary>
    private DiscoveryControl _control = new();

    /// <summary>
    /// 已交付的详细结果
    /// </summary>
    private readonly List<ScanDetail> _results = [];

    /// <summary>
    /// 最近一次有效进度
    /// </summary>
    private ScanProgress? _progress;
    #endregion

    #region Prop
    /// <summary>
    /// 取一致快照，汇总在读取时计算
    /// </summary>
    public ScanSnapshot? Current
    {
        get
        {
            lock (_gate)
                return _progress == null ? null : new(_progress, _results.ToArray());
        }
    }
    #endregion

    #region Ctor
    /// <summary>
    /// 创建有独立并发限制的扫描器
    /// </summary>
    /// <param name="settings">默认禁用可选分析</param>
    /// <param name="store">测试时使用隔离存储</param>
    /// <param name="discovery">默认使用本地只读发现器</param>
    public RepositoryScanner(
        ScanSettings? settings = null,
        ScanStore? store = null,
        IRepositoryDiscovery? discovery = null
    )
    {
        _settings = (settings ?? new([], [])).Checked();
        _slots = new(_settings.Concurrency);
        _store = store ?? new();
        _discovery = discovery ?? new RepositoryDiscovery();
    }
    #endregion

    #region Override IRepositoryScanner
    /// <inheritdoc />
    public async IAsyncEnumerable<RepositoryScan> ScanAsync(
        Guid scanId,
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        IProgress<ScanProgress> progress,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        var scope = roots.Select(r => RepositoryDiscovery.Normalize(r) ?? r).ToArray();
        var excluded = exclusions.Select(r => RepositoryDiscovery.Normalize(r) ?? r).ToArray();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = source.Token;
        var control = new DiscoveryControl();
        var channel = Channel.CreateBounded<ScanDetail>(_settings.Concurrency);
        long count = 0;
        lock (_gate)
        {
            _active?.CancelAsync();
            _active = source;
            _control = control;
            _results.Clear();
            _progress = new(scanId, ScanStage.Discovery, 0, null, DateTimeOffset.UtcNow);
        }
        void Report(ScanStage stage)
        {
            ScanProgress update;
            lock (_gate)
            {
                if (_active != source || token.IsCancellationRequested)
                    return;
                update = _progress = new(
                    scanId,
                    stage,
                    Interlocked.Read(ref count),
                    null,
                    DateTimeOffset.UtcNow
                );
            }
            progress.Report(update);
        }
        var producer = Task.Run(async () =>
        {
            try
            {
                Report(ScanStage.Discovery);
                var candidates = _discovery.DiscoverAsync(scope, excluded, true, control, token);
                var seen = new ConcurrentDictionary<StorageId, byte>();
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = _settings.Concurrency,
                    CancellationToken = token,
                };
                await Parallel.ForEachAsync(
                    candidates,
                    options,
                    async (item, ct) =>
                    {
                        await _slots.WaitAsync(ct);
                        try
                        {
                            await control.WaitAsync(ct);
                            ScanSettings.Active.Value = _settings;
                            var detail = await InspectAsync(
                                scanId,
                                item,
                                scope,
                                excluded,
                                seen,
                                control,
                                Report,
                                ct
                            );
                            Interlocked.Increment(ref count);
                            if (detail != null)
                                await channel.Writer.WriteAsync(detail, ct);
                        }
                        finally
                        {
                            _slots.Release();
                        }
                    }
                );
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                channel.Writer.TryComplete();
            }
            catch (Exception error)
            {
                channel.Writer.TryComplete(error);
            }
        });
        bool complete = false;
        try
        {
            await foreach (var detail in channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_active != source || token.IsCancellationRequested)
                        yield break;
                    _results.Add(detail);
                }
                yield return detail.Report.Scan;
            }
            complete = !token.IsCancellationRequested;
        }
        finally
        {
            if (!complete)
                await source.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
            ScanProgress? final = null;
            lock (_gate)
            {
                if (_active == source)
                {
                    _active = null;
                    var stage =
                        complete && !token.IsCancellationRequested
                            ? ScanStage.Completed
                            : ScanStage.Cancelled;
                    final = _progress = new(
                        scanId,
                        stage,
                        count,
                        stage == ScanStage.Completed ? count : null,
                        DateTimeOffset.UtcNow
                    );
                }
            }
            if (final != null)
            {
                progress.Report(final);
                await Task.Run(() => _store.Log(final)).ConfigureAwait(false);
            }
        }
    }
    #endregion

    #region 扫描控制
    /// <summary>
    /// 在下一个发现或仓库阶段边界暂停
    /// </summary>
    public void Pause()
    {
        lock (_gate)
            _control.Pause();
    }

    /// <summary>
    /// 放行本轮等待中的读取
    /// </summary>
    public void Resume()
    {
        lock (_gate)
            _control.Resume();
    }

    /// <summary>
    /// 停止本轮并保留已返回项
    /// </summary>
    public void Cancel()
    {
        lock (_gate)
            _active?.CancelAsync();
    }
    #endregion

    #region 单库分析
    /// <summary>
    /// 在解析真实身份后抢占本轮唯一的计量资格，隔离单库错误
    /// </summary>
    /// <param name="id">轮次标识</param>
    /// <param name="item">发现候选或跳过原因</param>
    /// <param name="roots">本轮明确授权范围</param>
    /// <param name="excluded">排除项</param>
    /// <param name="seen">已派发的真实公共目录身份</param>
    /// <param name="control">阶段暂停信号</param>
    /// <param name="report">阶段通知</param>
    /// <param name="token">本轮停止信号</param>
    /// <returns>单库明细，重复身份返回空</returns>
    private async Task<ScanDetail?> InspectAsync(
        Guid id,
        DiscoveryResult item,
        string[] roots,
        string[] excluded,
        ConcurrentDictionary<StorageId, byte> seen,
        DiscoveryControl control,
        Action<ScanStage> report,
        CancellationToken token
    )
    {
        var path = item.Path;
        var scan = new RepositoryScan(
            id,
            path,
            null,
            [],
            [],
            item.Issue == null ? [] : [item.Issue],
            Completeness.Unknown
        );
        IReadOnlyList<ObjectField>? fields = null;
        if (item.Issue != null)
            return new(new(scan, null, null), null);
        try
        {
            report(ScanStage.Identification);
            var root =
                roots
                    .Where(r =>
                        r is { Length: > 3 }
                        && (path == r || path.StartsWith(r + "\\", StringComparison.Ordinal))
                        && RepositoryDiscovery.Normalize(r) == r
                    )
                    .MinBy(r => r.Length)
                ?? throw new UnauthorizedAccessException();
            scan = await new RepositoryReader(root, excluded).ReadAsync(id, path, token);
            if (scan.Repository is not { CommonDirectory.Id: { } key } repo)
                return new(new(scan, null, null), null);
            if (!seen.TryAdd(key, 0))
                return null;
            await control.WaitAsync(token);
            report(ScanStage.Measurement);
            var storage = await new StorageMeter(root, excluded).ReadAsync(
                repo,
                scan.Worktrees,
                token
            );
            fields = storage.ObjectFields;
            scan = scan with { Measurements = storage.Measurements };
            if (
                storage.Measurements.Any(m =>
                    m.Category == StorageCategory.VolumeFree
                    && m.Logical.Bytes < _settings.MinimumFreeBytes
                )
            )
                scan = scan with
                {
                    Diagnostics =
                    [
                        .. scan.Diagnostics,
                        new(
                            "BelowFreeSpaceThreshold",
                            path,
                            "可用空间低于用户阈值",
                            [RepositoryAction.Compact, RepositoryAction.Expire],
                            true,
                            "核对卷可用空间"
                        ),
                    ],
                };
            await control.WaitAsync(token);
            report(ScanStage.Diagnosis);
            return new(
                await new RepositoryDiagnostics(root, excluded).ReadAsync(
                    scan,
                    _settings.Fsck,
                    _settings.AnalyzeSize,
                    token
                ),
                fields
            );
        }
        catch (Exception e) when (e is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            var failure = new Diagnostic(
                "ScanFailed",
                path,
                "未完成单库扫描",
                [RepositoryAction.Compact, RepositoryAction.Expire, RepositoryAction.PruneLfs],
                true,
                "核实目录和工具后重试"
            );
            return new(
                new(
                    scan with
                    {
                        Diagnostics = [.. scan.Diagnostics, failure],
                        Coverage = Completeness.Partial,
                    },
                    null,
                    null
                ),
                fields
            );
        }
    }
    #endregion
}
