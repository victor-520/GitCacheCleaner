using System.Text.Json;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 固定离线查询，禁止从界面传入命令行
/// </summary>
internal enum DiagnosticQuery
{
    /// <summary>
    /// 工作树与分支差异
    /// </summary>
    Status,

    /// <summary>
    /// 公共暂存栈引用
    /// </summary>
    Stash,

    /// <summary>
    /// 对象完整性
    /// </summary>
    Fsck,

    /// <summary>
    /// 历史规模
    /// </summary>
    Sizer,
}

/// <summary>
/// 基础风险和两项独立的可选证据，未取得结果时保留空值
/// </summary>
/// <param name="Scan">更新了工作树状态和风险的快照</param>
/// <param name="History">历史规模统计</param>
/// <param name="UnreachableObjects">完整检查成功时的不可达对象数，不能折算释放空间</param>
public sealed record RiskReport(RepositoryScan Scan, HistorySize? History, int? UnreachableObjects);

/// <summary>
/// git-sizer 第一版 JSON 的对象数量及最大文件内容长度
/// </summary>
/// <param name="Commits">提交数</param>
/// <param name="Trees">树对象数</param>
/// <param name="Blobs">文件内容对象数</param>
/// <param name="LargestBlobBytes">最大内容的未压缩字节数</param>
public sealed record HistorySize(long Commits, long Trees, long Blobs, long LargestBlobBytes)
{
    #region 历史统计解析
    /// <summary>
    /// 只接受明确请求的扁平计数格式，忽略路径等展示字段
    /// </summary>
    /// <param name="json">完整且未触发脱敏的标准输出</param>
    /// <returns>缺字段、重复键、负值或版本不符时为空</returns>
    internal static HistorySize? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(
                json,
                new JsonDocumentOptions { AllowDuplicateProperties = false }
            );
            var root = document.RootElement;
            bool Read(string key, out long value)
            {
                value = 0;
                return root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty(key, out var field)
                    && field.ValueKind == JsonValueKind.Number
                    && field.TryGetInt64(out value)
                    && value >= 0;
            }
            return
                Read("uniqueCommitCount", out var commits)
                && Read("uniqueTreeCount", out var trees)
                && Read("uniqueBlobCount", out var blobs)
                && Read("maxBlobSize", out var size)
                ? new(commits, trees, blobs, size)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
    #endregion
}
