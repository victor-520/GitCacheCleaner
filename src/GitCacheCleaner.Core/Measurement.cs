namespace GitCacheCleaner.Core;

/// <summary>
/// 区分数值缺失与已核实的零字节。
/// </summary>
public enum Completeness
{
    /// <summary>
    /// 无法给出可信数值。
    /// </summary>
    Unknown,

    /// <summary>
    /// 仅已覆盖范围有数值。
    /// </summary>
    Partial,

    /// <summary>
    /// 完整范围已确认。
    /// </summary>
    Known,

    /// <summary>
    /// 此范围不适用。
    /// </summary>
    NotApplicable,
}

/// <summary>
/// 同一实体的对象分项互斥，工作区包含构建缓存。
/// </summary>
public enum StorageCategory
{
    /// <summary>
    /// 松散对象。
    /// </summary>
    LooseObjects,

    /// <summary>
    /// 已打包对象。
    /// </summary>
    PackedObjects,

    /// <summary>
    /// 未归入前两项的对象存储。
    /// </summary>
    OtherObjects,

    /// <summary>
    /// 排除对象和媒体后的管理数据。
    /// </summary>
    Metadata,

    /// <summary>
    /// 独立 LFS 媒体。
    /// </summary>
    LfsMedia,

    /// <summary>
    /// 排除嵌套库及管理目录的工作区。
    /// </summary>
    WorkingTree,

    /// <summary>
    /// 工作区子集，仅展示。
    /// </summary>
    BuildCache,

    /// <summary>
    /// 卷可用字节，不属于占用量。
    /// </summary>
    VolumeFree,
}

/// <summary>
/// 同一存储分项独立报告两种字节口径，保留原始来源。
/// </summary>
/// <param name="Storage">实际计量位置。</param>
/// <param name="Category">覆盖范围。</param>
/// <param name="Logical">文件逻辑长度。</param>
/// <param name="Allocated">文件系统分配量。</param>
/// <param name="Source">采集方式或工具。</param>
/// <param name="MeasuredAt">带偏移的采集时刻。</param>
public sealed record Measurement(
    StorageLocation Storage,
    StorageCategory Category,
    ByteCount Logical,
    ByteCount Allocated,
    string Source,
    DateTimeOffset MeasuredAt
);
