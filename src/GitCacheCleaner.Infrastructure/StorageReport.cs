using System.Globalization;
using System.Numerics;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 遍历明细是唯一汇总来源，Git 的 KiB 统计只用于交叉核对
/// </summary>
/// <param name="Measurements">文件与卷的实测结果</param>
/// <param name="ObjectFields">按输出顺序保留重复字段，命令失败或数据残缺时为空</param>
public sealed record StorageReport(
    IReadOnlyList<Measurement> Measurements,
    IReadOnlyList<ObjectField>? ObjectFields
);

/// <summary>
/// 保留原始字段和值，区分对象数量和以 KiB 输出的大小
/// </summary>
/// <param name="Name">原始字段名</param>
/// <param name="RawValue">未经换算的值</param>
/// <param name="Number">已识别的非负数值</param>
/// <param name="Size">大小字段换算后的字节数</param>
public sealed record ObjectField(string Name, string RawValue, BigInteger? Number, ByteCount? Size)
{
    #region 对象统计解析
    /// <summary>
    /// 校验标准字段的完整性和唯一性，保留多个 alternate 和将来的扩展字段
    /// </summary>
    /// <param name="output">受限 Git 命令输出</param>
    /// <returns>缺少可靠证据时返回空引用</returns>
    internal static IReadOnlyList<ObjectField>? Parse(string? output)
    {
        if (output == null)
            return null;
        string[] required =
        [
            "count",
            "size",
            "in-pack",
            "packs",
            "size-pack",
            "prune-packable",
            "garbage",
            "size-garbage",
        ];
        var seen = new HashSet<string>();
        var fields = new List<ObjectField>();
        foreach (var line in output.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'))
        {
            int i = line.IndexOf(": ", StringComparison.Ordinal);
            if (i <= 0)
                return null;
            var key = line[..i];
            var value = line[(i + 2)..];
            BigInteger? number = null;
            if (required.Contains(key))
            {
                if (
                    !seen.Add(key)
                    || !BigInteger.TryParse(
                        value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var parsed
                    )
                )
                    return null;
                number = parsed;
            }
            fields.Add(
                new(
                    key,
                    value,
                    number,
                    key is "size" or "size-pack" or "size-garbage"
                        ? ByteCount.FromKiB(number!.Value)
                        : null
                )
            );
        }
        return seen.Count == required.Length ? fields.AsReadOnly() : null;
    }
    #endregion
}
