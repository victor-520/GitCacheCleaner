using System.IO;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.App.ViewModels;

/// <summary>
/// 缓存候选的计量结果，排序时使用原始字节数
/// </summary>
/// <param name="scan">候选快照</param>
/// <param name="text">当前界面语言</param>
public sealed class RepositoryRow(RepositoryScan scan, UiText text)
{
    #region Prop
    /// <summary>
    /// 多选汇总依赖的原始证据
    /// </summary>
    public RepositoryScan Scan { get; } = scan;

    /// <summary>
    /// 候选目录末段
    /// </summary>
    public string Name => Path.GetFileName(Scan.CandidatePath);

    /// <summary>
    /// 最近测量时间，失败时可能为空
    /// </summary>
    public DateTimeOffset? Time { get; } =
        scan.Measurements.Max(m => (DateTimeOffset?)m.MeasuredAt)?.ToLocalTime();

    /// <summary>
    /// 松散、打包及其他对象的逻辑大小
    /// </summary>
    public ByteCount Objects { get; } =
        StorageTotals
            .Calculate(
                scan.Measurements.Where(m =>
                    m.Category
                        is StorageCategory.LooseObjects
                            or StorageCategory.PackedObjects
                            or StorageCategory.OtherObjects
                )
            )
            .Logical.Size;

    /// <summary>
    /// 独立媒体占用
    /// </summary>
    public ByteCount Lfs { get; } =
        StorageTotals
            .Calculate(scan.Measurements.Where(m => m.Category == StorageCategory.LfsMedia))
            .Logical.Size;

    /// <summary>
    /// 工作区包含构建缓存
    /// </summary>
    public ByteCount Work { get; } =
        StorageTotals
            .Calculate(scan.Measurements.Where(m => m.Category == StorageCategory.WorkingTree))
            .Logical.Size;

    /// <summary>
    /// 单库去重后的两种计量口径
    /// </summary>
    public StorageTotals Total { get; } = StorageTotals.Calculate(scan.Measurements);

    /// <summary>
    /// 对象列显示值
    /// </summary>
    public string ObjectSize => text.Size(Objects);

    /// <summary>
    /// 媒体列显示值
    /// </summary>
    public string MediaSize => text.Size(Lfs);

    /// <summary>
    /// 工作区列显示值
    /// </summary>
    public string WorkSize => text.Size(Work);

    /// <summary>
    /// 逻辑大小列显示值
    /// </summary>
    public string TotalSize => text.Size(Total.Logical.Size);

    /// <summary>
    /// 当前扫描接口没有回收量证据
    /// </summary>
    public string Estimate => text["Unknown"];

    /// <summary>
    /// 本候选的采集状态
    /// </summary>
    public string Coverage => text[Scan.Coverage.ToString()];

    /// <summary>
    /// 保留阻断和未知的区别
    /// </summary>
    public string Risk =>
        text[
            Scan.Diagnostics.Any(d => d.Blocks) ? "Blocked"
            : Scan.Diagnostics.Count > 0 ? "Warning"
            : Scan.Coverage != Completeness.Known ? "Unknown"
            : "Clear"
        ];

    /// <summary>
    /// 按原文保留证据及处置建议
    /// </summary>
    public string Details =>
        string.Join(
            "\n\n",
            new[]
            {
                Name,
                Scan.CandidatePath,
                $"{Risk} · {Coverage}",
                $"{text["Logical"]}  {TotalSize}\n{text["Allocated"]}  {text.Size(Total.Allocated.Size)}",
            }
                .Concat(
                    Scan.Diagnostics.Select(d =>
                        $"{text[d.Blocks ? "Blocked" : "Warning"]} · {d.Code}\n{d.Scope}\n{d.Evidence}\n{d.Recommendation}"
                    )
                )
                .Concat(Total.Logical.Gaps.Select(g => $"{text["Gap"]} · {g.Category}\n{g.Reason}"))
                .Concat(
                    Scan.Coverage != Completeness.Known || Scan.Diagnostics.Count > 0
                        ? new[] { text["Advice"] }
                        : Array.Empty<string>()
                )
        );
    #endregion
}
