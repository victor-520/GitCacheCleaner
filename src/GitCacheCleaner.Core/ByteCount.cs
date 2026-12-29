using System.Numerics;

namespace GitCacheCleaner.Core;

/// <summary>
/// 非负整数，单位为字节。未知和不适用均不携带数值。
/// </summary>
public sealed record ByteCount
{
    #region Prop
    /// <summary>
    /// 标识数值适用范围。
    /// </summary>
    public Completeness State { get; }

    /// <summary>
    /// 部分结果仅表示已计入的字节，零不表示其余范围为空。
    /// </summary>
    public BigInteger? Bytes { get; }

    /// <summary>
    /// 不完整或不适用的原因，完整时为空。
    /// </summary>
    public string? Reason { get; }
    #endregion

    #region Ctor
    /// <summary>
    /// 统一校验大小与缺失原因，调用方通过对应状态的工厂创建。
    /// </summary>
    /// <param name="state">计量状态。</param>
    /// <param name="bytes">已覆盖的非负字节或空。</param>
    /// <param name="reason">缺失或排除依据。</param>
    private ByteCount(Completeness state, BigInteger? bytes, string? reason)
    {
        if (bytes?.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        if (state != Completeness.Known)
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        State = state;
        Bytes = bytes;
        Reason = reason;
    }
    #endregion

    #region 字节计量
    /// <summary>
    /// 记录已核实的完整范围。
    /// </summary>
    /// <param name="bytes">非负字节数。</param>
    /// <returns>完整结果。</returns>
    public static ByteCount Known(BigInteger bytes) => new(Completeness.Known, bytes, null);

    /// <summary>
    /// 将 Git 报告的大小字段换算为字节。
    /// </summary>
    /// <param name="kibibytes">单位为 KiB 的大小，不能传对象数量。</param>
    /// <returns>按 1024 换算的完整结果。</returns>
    public static ByteCount FromKiB(BigInteger kibibytes) => Known(kibibytes * 1024);

    /// <summary>
    /// 保留部分范围的实测值。
    /// </summary>
    /// <param name="bytes">已核实的非负字节。</param>
    /// <param name="reason">尚未计入的范围及原因。</param>
    /// <returns>部分结果。</returns>
    public static ByteCount Partial(BigInteger bytes, string reason) =>
        new(Completeness.Partial, bytes, reason);

    /// <summary>
    /// 记录缺失，避免把读取失败当作空目录。
    /// </summary>
    /// <param name="reason">无法计量的原因。</param>
    /// <returns>不带数值的未知结果。</returns>
    public static ByteCount Unknown(string reason) => new(Completeness.Unknown, null, reason);

    /// <summary>
    /// 排除裸库工作区等不适用项目。
    /// </summary>
    /// <param name="reason">该分项不适用的依据。</param>
    /// <returns>无数值且无需补测的结果。</returns>
    public static ByteCount NotApplicable(string reason) =>
        new(Completeness.NotApplicable, null, reason);
    #endregion
}
