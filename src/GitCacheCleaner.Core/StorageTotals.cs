using System.Numerics;

namespace GitCacheCleaner.Core;

/// <summary>
/// 指出未完全统计的位置和分项。
/// </summary>
/// <param name="Storage">受影响的存储路径与可用身份。</param>
/// <param name="Category">受影响分项。</param>
/// <param name="Reason">缺失、冲突或部分计量的原因。</param>
public sealed record CoverageGap(StorageLocation Storage, StorageCategory Category, string Reason);

/// <summary>
/// 只对本次提供的范围求和，保留可追溯的缺口。
/// </summary>
/// <param name="Size">选中分项总量或已覆盖的小计。</param>
/// <param name="Gaps">部分或未知项的范围。</param>
public sealed record StorageTotal(ByteCount Size, IReadOnlyList<CoverageGap> Gaps);

/// <summary>
/// 同一轮扫描内对独立存储求和，两种口径分别判断证据。
/// </summary>
/// <param name="Logical">逻辑长度汇总。</param>
/// <param name="Allocated">实际分配量汇总。</param>
public sealed record StorageTotals(StorageTotal Logical, StorageTotal Allocated)
{
    #region 空间汇总
    /// <summary>
    /// 按已解析的卷和实体身份去重，排除工作区子集与卷可用量。
    /// </summary>
    /// <param name="measurements">同一轮的分项，缺失的预期范围须提供未知占位。</param>
    /// <returns>逻辑长度与分配量的独立汇总。</returns>
    public static StorageTotals Calculate(IEnumerable<Measurement> measurements)
    {
        var rows = measurements
            .Where(x =>
                x.Category is not (StorageCategory.BuildCache or StorageCategory.VolumeFree)
            )
            .ToArray();
        return new(Sum(rows, x => x.Logical), Sum(rows, x => x.Allocated));
    }

    /// <summary>
    /// 只累加有身份且证据一致的分项。未知身份逐条列为缺口。
    /// </summary>
    /// <param name="rows">按业务规则筛选后的范围。</param>
    /// <param name="select">选择一种字节口径。</param>
    /// <returns>没有可信数值时保留未知或不适用状态。</returns>
    private static StorageTotal Sum(Measurement[] rows, Func<Measurement, ByteCount> select)
    {
        var gaps = new List<CoverageGap>();
        BigInteger? total = null;
        foreach (var group in rows.GroupBy(x => (x.Storage.Id, x.Category)))
        {
            var row = group.First();
            var values = group.Select(select).Distinct().ToArray();
            if (values.All(x => x.State == Completeness.NotApplicable))
                continue;
            if (group.Key.Id is null || values.Length != 1)
            {
                var reason = group.Key.Id is null ? "存储身份未确认" : "同一存储分项的计量结果冲突";
                foreach (var item in group)
                    gaps.Add(new(item.Storage, item.Category, reason));
                continue;
            }
            var value = values[0];
            if (value.Bytes is { } bytes)
                total = (total ?? BigInteger.Zero) + bytes;
            if (value.Reason is { } cause)
                gaps.Add(new(row.Storage, row.Category, cause));
        }
        var size = total switch
        {
            null when rows.Length == 0 => ByteCount.Unknown("没有占用量测量记录"),
            null when gaps.Count == 0 => ByteCount.NotApplicable("所有分项均不适用"),
            null => ByteCount.Unknown("没有可核实的分项"),
            { } bytes when gaps.Count > 0 => ByteCount.Partial(
                bytes,
                "仅包含已核实范围，缺口见 Gaps"
            ),
            { } bytes => ByteCount.Known(bytes),
        };
        return new(size, gaps.AsReadOnly());
    }
    #endregion
}
