namespace GitCacheCleaner.Core;

/// <summary>
/// 固定本轮交付的候选与范围，原始诊断仅供内存使用
/// </summary>
/// <param name="Id">扫描标识</param>
/// <param name="Started">启动时刻</param>
/// <param name="Ended">停止接收结果的时刻</param>
/// <param name="Outcome">终态，与采集完整性分开记录</param>
/// <param name="Roots">扫描根</param>
/// <param name="Exclusions">排除项</param>
/// <param name="Rows">筛选前的全部结果</param>
public sealed record ScanReport(
    Guid Id,
    DateTimeOffset Started,
    DateTimeOffset Ended,
    string Outcome,
    IReadOnlyList<string> Roots,
    IReadOnlyList<string> Exclusions,
    IReadOnlyList<RepositoryScan> Rows
)
{
    #region Prop
    /// <summary>
    /// 与汇总一同固定，避免复制快照时单独替换终态
    /// </summary>
    public string Outcome { get; } = Outcome;

    /// <summary>
    /// 与汇总对应的原始候选集合
    /// </summary>
    public IReadOnlyList<RepositoryScan> Rows { get; } = Rows;

    /// <summary>
    /// 中断时已核实的占用仅作为小计
    /// </summary>
    public StorageTotals Totals { get; } = Summarize(Rows, Outcome is "Cancelled" or "Failed");

    /// <summary>
    /// 结合未处理范围和逻辑字节证据判断整体覆盖
    /// </summary>
    public Completeness Coverage =>
        Outcome is "Cancelled" or "Failed"
        || Rows.Any(r => r.Coverage != Completeness.Known || r.Measurements.Count == 0)
            ? Completeness.Partial
            : Totals.Logical.Size.State;
    #endregion

    #region 空间汇总
    /// <summary>
    /// 保留去重缺口，同时标记没有测量记录的候选
    /// </summary>
    /// <param name="rows">全量或选中范围</param>
    /// <param name="interrupted">是否提前终止</param>
    /// <returns>逻辑和分配字节的独立汇总</returns>
    public static StorageTotals Summarize(
        IEnumerable<RepositoryScan> rows,
        bool interrupted = false
    )
    {
        var totals = StorageTotals.Calculate(rows.SelectMany(r => r.Measurements));
        if (
            !interrupted
            && rows.All(r => r.Measurements.Count > 0 && r.Coverage == Completeness.Known)
        )
            return totals;
        static StorageTotal Mark(StorageTotal total) =>
            total.Size.State == Completeness.Known
                ? total with
                {
                    Size = ByteCount.Partial(total.Size.Bytes!.Value, "扫描范围不完整"),
                }
                : total;
        return new(Mark(totals.Logical), Mark(totals.Allocated));
    }
    #endregion
}
