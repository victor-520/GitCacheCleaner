using System.Numerics;
using GitCacheCleaner.Core;
using Xunit;

namespace GitCacheCleaner.UnitTests;

/// <summary>
/// 用内存构造的存储分项验证边界、覆盖范围和去重规则。
/// </summary>
public sealed class StorageTotalsTests
{
    #region 统计规则验证
    /// <summary>
    /// 完整零值不等同于缺失，分配量缺失不影响逻辑总数。
    /// </summary>
    [Fact]
    public void KnownZeroIsNotMissing()
    {
        var result = StorageTotals.Calculate([Row("a", ByteCount.Known(0))]);
        Assert.Equal(ByteCount.Known(0), result.Logical.Size);
        Assert.Empty(result.Logical.Gaps);
        Assert.Equal(Completeness.Unknown, result.Allocated.Size.State);
        Assert.Null(result.Allocated.Size.Bytes);
    }

    /// <summary>
    /// 空输入和全部未知都没有可用总数。
    /// </summary>
    [Fact]
    public void MissingIsNotZero()
    {
        var empty = StorageTotals.Calculate([]);
        var missing = StorageTotals.Calculate([Row("a", ByteCount.Unknown("无权限"))]);
        Assert.Equal(Completeness.Unknown, empty.Logical.Size.State);
        Assert.Null(empty.Logical.Size.Bytes);
        Assert.Equal(Completeness.Unknown, missing.Logical.Size.State);
        Assert.Null(missing.Logical.Size.Bytes);
        Assert.Equal("无权限", Assert.Single(missing.Logical.Gaps).Reason);
    }

    /// <summary>
    /// 裸库工作区不构成缺口。
    /// </summary>
    [Fact]
    public void BareWorkspaceIsNotApplicable()
    {
        var bare = Row(null, ByteCount.NotApplicable("裸库"), StorageCategory.WorkingTree);
        var result = StorageTotals.Calculate([bare]);
        Assert.Equal(Completeness.NotApplicable, result.Logical.Size.State);
        Assert.Null(result.Logical.Size.Bytes);
        Assert.Empty(result.Logical.Gaps);
        Assert.Equal(
            ByteCount.Known(8),
            StorageTotals.Calculate([bare, Row("a", ByteCount.Known(8))]).Logical.Size
        );
    }

    /// <summary>
    /// KiB 换算与合计均可超过 64 位整数上限。
    /// </summary>
    [Fact]
    public void LargeSizesDoNotWrap()
    {
        var large = ByteCount.FromKiB(ulong.MaxValue);
        var result = StorageTotals.Calculate([Row("a", large), Row("b", large)]);
        Assert.Equal(ByteCount.Known((BigInteger)ulong.MaxValue * 2048), result.Logical.Size);
    }

    /// <summary>
    /// 拒绝负值、无依据的部分值和空身份。
    /// </summary>
    [Fact]
    public void RejectInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteCount.Known(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ByteCount.Partial(-1, "缺失"));
        Assert.Throws<ArgumentException>(() => ByteCount.Partial(1, " "));
        Assert.Throws<ArgumentException>(() => new StorageId("", "a"));
    }

    /// <summary>
    /// 已覆盖字节参与小计，缺失范围逐项可查。
    /// </summary>
    [Fact]
    public void PartialScopeIsTraceable()
    {
        var result = StorageTotals.Calculate(
            [
                Row("a", ByteCount.Known(3)),
                Row("b", ByteCount.Partial(4, "目录未读完")),
                Row("c", ByteCount.Unknown("盘已断开")),
            ]
        );
        Assert.Equal(Completeness.Partial, result.Logical.Size.State);
        Assert.Equal(new BigInteger(7), result.Logical.Size.Bytes);
        Assert.Collection(
            result.Logical.Gaps,
            g => Assert.Equal("b", g.Storage.Id?.FileId),
            g => Assert.Equal("c", g.Storage.Id?.FileId)
        );
    }

    /// <summary>
    /// 两棵工作树共享对象库，工作区内的构建缓存不再相加。
    /// </summary>
    [Fact]
    public void SharedObjectsAndCacheCountOnce()
    {
        const int mib = 1024 * 1024;
        var objects = Row("objects", ByteCount.Known(100 * mib));
        var alias = objects with
        {
            Storage = new("alias", objects.Storage.Id),
            Source = "另一路径",
        };
        var rows = new[]
        {
            objects,
            alias,
            Row("first", ByteCount.Known(20 * mib), StorageCategory.WorkingTree),
            Row("second", ByteCount.Known(30 * mib), StorageCategory.WorkingTree),
            Row("cache", ByteCount.Known(5 * mib), StorageCategory.BuildCache),
            Row("volume", ByteCount.Known(99 * mib), StorageCategory.VolumeFree),
        };
        Assert.Equal(ByteCount.Known(150 * mib), StorageTotals.Calculate(rows).Logical.Size);
    }

    /// <summary>
    /// 不同卷的相同文件编号和同库不同对象分项均应计入。
    /// </summary>
    [Fact]
    public void IdentityIncludesVolumeAndPartition()
    {
        var packed = Row("1", ByteCount.Known(5));
        var loose = packed with { Category = StorageCategory.LooseObjects };
        var other = packed with { Storage = new("other", new StorageId("B", "1")) };
        Assert.Equal(
            ByteCount.Known(15),
            StorageTotals.Calculate([packed, loose, other]).Logical.Size
        );
    }

    /// <summary>
    /// 不凭相同路径合并身份未确认的候选。
    /// </summary>
    [Fact]
    public void UnresolvedIdentityIsNotGuessed()
    {
        var row = Row(null, ByteCount.Known(17));
        var result = StorageTotals.Calculate([row, row, Row("a", ByteCount.Known(0))]);
        Assert.Equal(Completeness.Partial, result.Logical.Size.State);
        Assert.Equal(BigInteger.Zero, result.Logical.Size.Bytes);
        Assert.Equal(2, result.Logical.Gaps.Count);
    }

    /// <summary>
    /// 同源逻辑值冲突时拒绝任取一条，分配量仍可独立去重。
    /// </summary>
    [Fact]
    public void ConflictingReadingsDoNotDependOnOrder()
    {
        var a = Row("a", ByteCount.Known(5)) with { Allocated = ByteCount.Known(4096) };
        var b = a with { Logical = ByteCount.Known(6) };
        var result = StorageTotals.Calculate([a, b]);
        Assert.Equal(Completeness.Unknown, result.Logical.Size.State);
        Assert.Equal(result.Logical.Size, StorageTotals.Calculate([b, a]).Logical.Size);
        Assert.Equal(ByteCount.Known(4096), result.Allocated.Size);
    }
    #endregion

    #region 样本构造
    /// <summary>
    /// 提供固定来源和时刻，默认不假定分配量与逻辑长度相同。
    /// </summary>
    /// <param name="id">为空时模拟无法解析身份。</param>
    /// <param name="size">逻辑长度。</param>
    /// <param name="category">分项类别，默认表示包文件。</param>
    /// <returns>独立的内存测量样本。</returns>
    private static Measurement Row(
        string? id,
        ByteCount size,
        StorageCategory category = StorageCategory.PackedObjects
    ) =>
        new(
            new StorageLocation(id ?? "unresolved", id is null ? null : new StorageId("A", id)),
            category,
            size,
            ByteCount.Unknown("未测分配量"),
            "fixture",
            DateTimeOffset.UnixEpoch
        );
    #endregion
}
