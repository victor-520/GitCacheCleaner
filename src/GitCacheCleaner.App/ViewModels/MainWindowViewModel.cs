using System.Collections.ObjectModel;
using System.ComponentModel;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.App.ViewModels;

/// <summary>
/// 在调用线程的同步上下文中接收只读扫描结果
/// </summary>
public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    #region Field
    /// <summary>
    /// 仅接入只读用例
    /// </summary>
    private readonly IRepositoryScanner scanner;

    /// <summary>
    /// 控制当前扫描在阶段边界等待
    /// </summary>
    private readonly Action<bool> pause;

    /// <summary>
    /// 扫描期间沿用已配置的排除范围
    /// </summary>
    private readonly IReadOnlyList<string> exclusions;

    /// <summary>
    /// 仅当前轮次可以更新界面
    /// </summary>
    private CancellationTokenSource? active;

    /// <summary>
    /// 全部结果，独立于搜索视图
    /// </summary>
    private readonly List<RepositoryRow> all = [];

    /// <summary>
    /// 当前选择的可见行
    /// </summary>
    private RepositoryRow[] selection = [];

    /// <summary>
    /// 当前状态的文案键
    /// </summary>
    private string state = "Idle";

    /// <summary>
    /// 最近汇总的逻辑大小
    /// </summary>
    private ByteCount total = ByteCount.Unknown("未扫描");

    /// <summary>
    /// 最近汇总时刻，用于限制增量重算频率
    /// </summary>
    private long lastUpdate;

    /// <summary>
    /// 通过绑定通知状态与汇总变化
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;
    #endregion

    #region Prop
    /// <summary>
    /// 主窗口产品名
    /// </summary>
    public string Title => "GitCacheCleaner";

    /// <summary>
    /// 本轮语言资源
    /// </summary>
    public UiText Text { get; private set; }

    /// <summary>
    /// 用户明确选择的扫描范围
    /// </summary>
    public ObservableCollection<string> Roots { get; }

    /// <summary>
    /// 供虚拟化表格使用的搜索结果
    /// </summary>
    public ObservableCollection<RepositoryRow> Rows { get; } = [];

    /// <summary>
    /// 是否仍在等待本轮结束
    /// </summary>
    public bool Busy => active != null;

    /// <summary>
    /// 仅扫描或暂停时接受控制操作
    /// </summary>
    public bool CanControl => state is "Loading" or "Paused";

    /// <summary>
    /// 扫描中禁止改变根集合
    /// </summary>
    public bool CanEdit => !Busy;

    /// <summary>
    /// 最后结束的一轮，开始刷新或改变范围即失效
    /// </summary>
    public ScanReport? Report { get; private set; }

    /// <summary>
    /// 仅允许导出已停止接收候选的轮次
    /// </summary>
    public bool CanReport => Report != null && !Busy;

    /// <summary>
    /// 暂停与恢复共用入口
    /// </summary>
    public string PauseLabel => Text[state == "Paused" ? "Resume" : "Pause"];

    /// <summary>
    /// 区分扫描无结果与筛选无命中
    /// </summary>
    public string Status => Text[state == "Done" && Rows.Count == 0 ? "NoMatch" : state];

    /// <summary>
    /// 全部候选的逻辑占用，未完成时标记范围缺口
    /// </summary>
    public string Summary =>
        $"{Text["All"]}  {all.Count}   ·   {Text["Logical"]}  {Text.Size(total)}"
        + (
            all.Count > 0 && state != "Done" && total.State != Completeness.Partial
                ? $" · {Text["Partial"]}"
                : ""
        );

    /// <summary>
    /// 当前选中范围的去重占用
    /// </summary>
    public string Selected =>
        $"{Text["Selected"]}  {selection.Length}"
        + (selection.Length == 0 ? "" : $"  ·  {Text.Size(Sum(selection))}");

    /// <summary>
    /// 多选时展示首个选中候选的诊断
    /// </summary>
    public string Details => selection.FirstOrDefault()?.Details ?? Text["Pick"];

    /// <summary>
    /// 路径子串匹配，保留扫描中的后续命中
    /// </summary>
    public string Query
    {
        get => field;
        set
        {
            if (field == value)
                return;
            field = value;
            Filter();
        }
    } = "";
    #endregion

    #region Ctor
    /// <summary>
    /// 注入扫描器和会话设置，不自动启动扫描
    /// </summary>
    /// <param name="scanner">只读扫描用例</param>
    /// <param name="pause">暂停或恢复回调</param>
    /// <param name="roots">初始根目录</param>
    /// <param name="exclusions">排除目录</param>
    /// <param name="english">初始语言是否为英文</param>
    public MainWindowViewModel(
        IRepositoryScanner scanner,
        Action<bool> pause,
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        bool english = false
    )
    {
        this.scanner = scanner;
        this.pause = pause;
        Roots = new(roots.Distinct(StringComparer.OrdinalIgnoreCase));
        this.exclusions = exclusions;
        Text = new(english);
    }
    #endregion

    #region 扫描控制
    /// <summary>
    /// 替换旧轮次，异步逐行呈现已完成候选
    /// </summary>
    /// <returns>本轮收尾任务</returns>
    public async Task RefreshAsync()
    {
        Cancel();
        if (Roots.Count == 0)
        {
            Reset();
            return;
        }
        using var source = new CancellationTokenSource();
        active = source;
        var id = Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        var roots = Roots.ToArray();
        var excluded = exclusions.ToArray();
        Reset();
        state = "Loading";
        Notify();
        try
        {
            await foreach (
                var scan in scanner.ScanAsync(
                    id,
                    roots,
                    excluded,
                    new Progress<ScanProgress>(),
                    source.Token
                )
            )
            {
                if (active != source || source.IsCancellationRequested)
                    break;
                if (scan.ScanId != id)
                    continue;
                var row = new RepositoryRow(scan, Text);
                all.Add(row);
                if (Matches(row))
                    Rows.Add(row);
                if (all.Count == 1 || Environment.TickCount64 - lastUpdate >= 250)
                {
                    total = Sum(all);
                    lastUpdate = Environment.TickCount64;
                    Notify();
                }
                if (all.Count % 32 == 0)
                    await Task.Yield();
            }
            if (active == source)
                state =
                    source.IsCancellationRequested ? "Cancelled"
                    : all.Count == 0 ? "Empty"
                    : "Done";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (active == source)
                state = source.IsCancellationRequested ? "Cancelled" : "Failed";
        }
        finally
        {
            if (active == source)
            {
                active = null;
                Report = new(
                    id,
                    started,
                    DateTimeOffset.UtcNow,
                    state,
                    roots,
                    excluded,
                    all.Select(r => r.Scan).ToArray()
                );
                total = Report.Totals.Logical.Size;
                Notify();
            }
        }
    }

    /// <summary>
    /// 请求停止派发，保留已显示的行
    /// </summary>
    public void Cancel()
    {
        if (active is null || active.IsCancellationRequested)
            return;
        state = "Stopping";
        _ = active.CancelAsync();
        Notify();
    }

    /// <summary>
    /// 在当前扫描阶段之间暂停或继续
    /// </summary>
    public void TogglePause()
    {
        if (!CanControl)
            return;
        bool waiting = state == "Loading";
        pause(waiting);
        state = waiting ? "Paused" : "Loading";
        Notify();
    }

    /// <summary>
    /// 范围变化时作废旧结果
    /// </summary>
    public void Reset()
    {
        state = "Idle";
        Report = null;
        all.Clear();
        total = Sum(all);
        Filter();
    }
    #endregion

    #region 搜索与汇总
    /// <summary>
    /// 切换文案并按原始证据重建行
    /// </summary>
    /// <param name="english">是否显示英文</param>
    public void ChangeLanguage(bool english)
    {
        Text = new(english);
        for (int i = 0; i < all.Count; i++)
            all[i] = new(all[i].Scan, Text);
        Filter();
    }

    /// <summary>
    /// 同步表格的多选快照
    /// </summary>
    /// <param name="rows">表格当前选中行</param>
    public void Select(IEnumerable<RepositoryRow> rows)
    {
        selection = rows.ToArray();
        PropertyChanged?.Invoke(this, new(nameof(Selected)));
        PropertyChanged?.Invoke(this, new(nameof(Details)));
    }

    /// <summary>
    /// 按路径忽略大小写筛选
    /// </summary>
    /// <param name="row">候选行</param>
    /// <returns>路径是否命中</returns>
    private bool Matches(RepositoryRow row) =>
        row.Scan.CandidatePath.Contains(Query.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 清除不可见选择并重建筛选视图
    /// </summary>
    private void Filter()
    {
        selection = [];
        Rows.Clear();
        foreach (var row in all.Where(Matches))
            Rows.Add(row);
        Notify();
    }

    /// <summary>
    /// 复用实体去重规则，无测量的失败项也保留缺口
    /// </summary>
    /// <param name="rows">待汇总候选</param>
    /// <returns>已核实范围的逻辑占用</returns>
    private static ByteCount Sum(IEnumerable<RepositoryRow> rows)
    {
        return ScanReport.Summarize(rows.Select(r => r.Scan)).Logical.Size;
    }

    /// <summary>
    /// 批量刷新依赖于当前轮次和语言的绑定
    /// </summary>
    private void Notify() => PropertyChanged?.Invoke(this, new(string.Empty));
    #endregion
}
