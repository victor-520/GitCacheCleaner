using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 从只读扫描生成本地报告，禁止序列化原始诊断、工具输出或异常
/// </summary>
public static class ReportExport
{
    #region Field
    /// <summary>
    /// JSON 和 CSV 共用字段语义，字节用十进制字符串保留任意精度
    /// </summary>
    private const string Schema = "1.0";

    /// <summary>
    /// 解释计量边界，避免将明细相加或视作可回收量
    /// </summary>
    private const string Limits =
        "仅含本轮已采集范围，未知不等于零。合计按实体与类别去重，排除构建缓存和卷可用量。分配量可能未知，占用不代表可释放空间。离线状态不证明远端已同步。";

    /// <summary>
    /// 拒绝 URL、用户信息和疑似凭据所在的整个字段
    /// </summary>
    private static readonly Regex Sensitive = new(
        @"[:][/\\]{2}|@|[?&#]|(?:stderr|token|password|passwd|secret|authorization|api[-_]?key|credential|bearer|gh[pousr]_|github_pat_|glpat-)|:[^\\/]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking
    );
    #endregion

    #region 本地导出
    /// <summary>
    /// 在用户选择的本地目录创建唯一文件，拒绝扫描范围及仓库内部目录
    /// </summary>
    /// <param name="report">已结束的扫描</param>
    /// <param name="directory">已存在的输出目录</param>
    /// <param name="csv">为真时输出带 UTF-8 签名的表格</param>
    /// <returns>新建文件名</returns>
    public static string Save(ScanReport report, string directory, bool csv)
    {
        if (!CliTrust.Local(directory) || !Directory.Exists(directory))
            throw new UnauthorizedAccessException();
        var blocked = report
            .Roots.Concat(report.Exclusions)
            .Concat(report.Rows.Select(r => r.CandidatePath))
            .Concat(report.Rows.SelectMany(r => Locations(r).Select(x => x.Location.Path)))
            .Concat(report.Rows.SelectMany(r => r.Measurements.Select(m => m.Storage.Path)));
        foreach (var path in blocked)
        {
            if (!Path.IsPathFullyQualified(path))
                continue;
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (
                directory.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || directory.StartsWith(
                    Path.EndsInDirectorySeparator(prefix) ? prefix : prefix + "\\",
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new UnauthorizedAccessException();
        }
        for (DirectoryInfo? parent = new(directory); parent != null; parent = parent.Parent)
        {
            if (
                parent.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || Exists(parent, ".git")
                || (Exists(parent, "HEAD") && Exists(parent, "objects"))
            )
                throw new UnauthorizedAccessException();
        }
        var name = $"GitCacheCleaner-{Guid.NewGuid():N}.{(csv ? "csv" : "json")}";
        WriteNew(report, Path.Combine(directory, name), csv);
        return name;
    }

    /// <summary>
    /// 权限不足时中止，只有明确缺失才允许继续
    /// </summary>
    /// <param name="parent">已检查的祖先</param>
    /// <param name="marker">仓库标记</param>
    /// <returns>是否发现标记</returns>
    private static bool Exists(DirectoryInfo parent, string marker)
    {
        try
        {
            File.GetAttributes(Path.Combine(parent.FullName, marker));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// 独占创建，已存在时不打开原文件
    /// </summary>
    /// <param name="report">本轮快照</param>
    /// <param name="path">已检查范围内的新文件路径</param>
    /// <param name="csv">选择表格或结构化文档</param>
    internal static void WriteNew(ScanReport report, string path, bool csv)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (csv)
            WriteCsv(report, file);
        else
            JsonSerializer.Serialize(
                file,
                new
                {
                    SchemaVersion = Schema,
                    report.Id,
                    report.Started,
                    report.Ended,
                    Outcome = Status(report),
                    Coverage = report.Coverage.ToString(),
                    LogicalGaps = Gaps(report.Totals.Logical),
                    AllocatedGaps = Gaps(report.Totals.Allocated),
                    Roots = report.Roots.Select(Safe),
                    Exclusions = report.Exclusions.Select(Safe),
                    Limitations = Limits,
                    Logical = Size(report.Totals.Logical.Size),
                    Allocated = Size(report.Totals.Allocated.Size),
                    Repositories = report.Rows.Select(r => new
                    {
                        Candidate = Safe(r.CandidatePath),
                        Coverage = r.Coverage.ToString(),
                        IsBare = r.Repository?.IsBare,
                        IsShallow = r.Repository?.IsShallow,
                        IsPartialClone = r.Repository?.IsPartialClone,
                        Storage = Locations(r)
                            .Select(x => new { x.Role, Location = Location(x.Location) }),
                        Risks = r.Diagnostics.Select(d => new
                        {
                            Code = Code(d),
                            d.Blocks,
                            Actions = d.Actions.Select(a => a.ToString()),
                        }),
                        Measurements = r.Measurements.Select(m => new
                        {
                            Category = m.Category.ToString(),
                            Storage = Location(m.Storage),
                            m.MeasuredAt,
                            Logical = Size(m.Logical),
                            Allocated = Size(m.Allocated),
                        }),
                    }),
                }
            );
    }
    #endregion

    #region 安全字段
    /// <summary>
    /// 只接受窗口产生的终态
    /// </summary>
    /// <param name="report">本轮快照</param>
    /// <returns>与语言无关的状态</returns>
    private static string Status(ScanReport report) =>
        report.Outcome is "Done" or "Empty" or "Failed" or "Cancelled" ? report.Outcome : "Unknown";

    /// <summary>
    /// 可疑路径整体遮盖，不尝试拆解密码
    /// </summary>
    /// <param name="value">本地路径或实体标识</param>
    /// <returns>可写入本地报告的字段</returns>
    private static string Safe(string value) => Sensitive.IsMatch(value) ? "[redacted]" : value;

    /// <summary>
    /// 未识别的风险只保留阻断属性与动作
    /// </summary>
    /// <param name="risk">内存诊断</param>
    /// <returns>已知原因码或占位符</returns>
    private static string Code(Diagnostic risk) =>
        risk.Code
            is "AccessDenied"
                or "BelowFreeSpaceThreshold"
                or "Busy"
                or "FsckUnverified"
                or "IdentityUnknown"
                or "IncompleteState"
                or "InsufficientSpace"
                or "InvalidExclusion"
                or "InvalidHead"
                or "LocalChanges"
                or "MissingHead"
                or "PartialClone"
                or "ReadFailed"
                or "ScanFailed"
                or "Shallow"
                or "SharedStorage"
                or "SizerUnavailable"
                or "StorageUnavailable"
                or "UnbornHead"
                or "Uninitialized"
                or "UnsafeConfig"
                or "UntrustedPath"
                or "VerificationFailed"
                or "Unavailable"
                or "ToolChanged"
                or "ToolUnavailable"
                or "LaunchFailed"
                or "TimedOut"
                or "NonZeroExit"
                or "InvalidEncoding"
                or "TerminationUnknown"
                or "Truncated"
                or "UnsupportedVersion"
            ? risk.Code
            : "Unknown";

    /// <summary>
    /// 仅保留缺口位置和类别，避免转发未经审查的原因文本
    /// </summary>
    /// <param name="total">单个口径的去重合计</param>
    /// <returns>未完整计入的分项</returns>
    private static IEnumerable<object> Gaps(StorageTotal total) =>
        total.Gaps.Select(g => new
        {
            Category = g.Category.ToString(),
            Storage = Location(g.Storage),
        });

    /// <summary>
    /// 保留实体身份缺失状态
    /// </summary>
    /// <param name="item">定位结果</param>
    /// <returns>脱敏路径和卷内标识</returns>
    private static object Location(StorageLocation item) =>
        new
        {
            Path = Safe(item.Path),
            Volume = item.Id == null ? null : Safe(item.Id.Volume),
            FileId = item.Id == null ? null : Safe(item.Id.FileId),
        };

    /// <summary>
    /// 展开公共目录、共享池及独立工作树
    /// </summary>
    /// <param name="row">单个候选</param>
    /// <returns>存储角色与定位结果</returns>
    private static IEnumerable<(string Role, StorageLocation Location)> Locations(
        RepositoryScan row
    )
    {
        if (row.Repository is { } repo)
        {
            yield return ("CommonDirectory", repo.CommonDirectory);
            yield return ("Objects", repo.Objects);
            foreach (var pool in repo.Alternates)
                yield return ("Alternate", pool);
            if (repo.LfsMedia != null)
                yield return ("LfsMedia", repo.LfsMedia);
        }
        foreach (var tree in row.Worktrees)
        {
            yield return ("Worktree", tree.Root);
            yield return ("GitDirectory", tree.GitDirectory);
            yield return ("Index", tree.Index);
        }
    }

    /// <summary>
    /// 缺失的字节保留空值，排除自由文本原因
    /// </summary>
    /// <param name="count">单一计量口径</param>
    /// <returns>状态与精确字节</returns>
    private static object Size(ByteCount count) =>
        new
        {
            State = count.State.ToString(),
            Bytes = count.Bytes?.ToString(CultureInfo.InvariantCulture),
        };
    #endregion

    #region 表格与日志
    /// <summary>
    /// 所有单元格引用并转义，跳过前导空白和不可见格式字符检查公式
    /// </summary>
    /// <param name="value">已脱敏字段</param>
    /// <returns>一个 CSV 单元格</returns>
    private static string Cell(string? value)
    {
        value ??= "";
        var first = value.FirstOrDefault(c =>
            !char.IsWhiteSpace(c)
            && !char.IsControl(c)
            && char.GetUnicodeCategory(c) != UnicodeCategory.Format
        );
        if (
            "=+-@＝＋－＠".Contains(first)
            || value.StartsWith('\t')
            || value.StartsWith('\r')
            || value.StartsWith('\n')
        )
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// 首行数据为去重合计，其余记录通过候选序号关联
    /// </summary>
    /// <param name="report">本轮快照</param>
    /// <param name="stream">新建文件</param>
    private static void WriteCsv(ScanReport report, Stream stream)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(true)) { NewLine = "\r\n" };
        writer.WriteLine(
            "SchemaVersion,ScanId,Kind,Number,Candidate,Coverage,Role,Path,Volume,FileId,LogicalState,LogicalBytes,AllocatedState,AllocatedBytes,MeasuredAt,Code,Blocks,Actions,Started,Ended,Outcome,Limitations"
        );
        int number = 0;
        RepositoryScan? row = null;
        void Line(
            string kind,
            string? role = null,
            StorageLocation? storage = null,
            ByteCount? logical = null,
            ByteCount? allocated = null,
            DateTimeOffset? time = null,
            Diagnostic? risk = null
        )
        {
            string?[] fields =
            [
                Schema,
                report.Id.ToString(),
                kind,
                row == null ? null : number.ToString(CultureInfo.InvariantCulture),
                row == null ? null : Safe(row.CandidatePath),
                row?.Coverage.ToString() ?? (kind == "Total" ? report.Coverage.ToString() : null),
                role,
                storage == null ? null : Safe(storage.Path),
                storage?.Id == null ? null : Safe(storage.Id.Volume),
                storage?.Id == null ? null : Safe(storage.Id.FileId),
                logical?.State.ToString(),
                logical?.Bytes?.ToString(CultureInfo.InvariantCulture),
                allocated?.State.ToString(),
                allocated?.Bytes?.ToString(CultureInfo.InvariantCulture),
                time?.ToString("O"),
                risk == null ? null : Code(risk),
                risk?.Blocks.ToString(),
                risk == null ? null : string.Join("|", risk.Actions),
                report.Started.ToString("O"),
                report.Ended.ToString("O"),
                Status(report),
                kind == "Total" ? Limits : null,
            ];
            writer.WriteLine(string.Join(",", fields.Select(Cell)));
        }
        Line("Total", logical: report.Totals.Logical.Size, allocated: report.Totals.Allocated.Size);
        foreach (var gap in report.Totals.Logical.Gaps)
            Line("LogicalGap", gap.Category.ToString(), gap.Storage);
        foreach (var gap in report.Totals.Allocated.Gaps)
            Line("AllocatedGap", gap.Category.ToString(), gap.Storage);
        foreach (var root in report.Roots)
            Line("Root", storage: new(root, null));
        foreach (var excluded in report.Exclusions)
            Line("Exclusion", storage: new(excluded, null));
        foreach (var item in report.Rows)
        {
            row = item;
            number++;
            Line("Repository");
            foreach (var (role, storage) in Locations(item))
                Line("Location", role, storage);
            foreach (var m in item.Measurements)
                Line(
                    "Measurement",
                    m.Category.ToString(),
                    m.Storage,
                    m.Logical,
                    m.Allocated,
                    m.MeasuredAt
                );
            foreach (var d in item.Diagnostics)
                Line("Risk", risk: d);
        }
    }

    /// <summary>
    /// 剪贴板仅使用轮次、计量状态和原因码，不含本地路径或工具文本
    /// </summary>
    /// <param name="report">已结束的扫描</param>
    /// <returns>按候选序号定位的诊断摘要</returns>
    public static string Log(ScanReport report)
    {
        var total = report.Totals.Logical.Size;
        var log = new StringBuilder()
            .AppendLine(
                $"GitCacheCleaner {Schema} {report.Id} {report.Started:O} / {report.Ended:O} {Status(report)}"
            )
            .AppendLine(
                $"Repositories={report.Rows.Count} Coverage={report.Coverage} LogicalBytes={total.Bytes} ({total.State})"
            );
        int index = 0;
        foreach (var row in report.Rows)
        {
            log.Append($"#{++index} {row.Coverage}");
            foreach (var risk in row.Diagnostics)
                log.Append($" {Code(risk)}(Blocks={risk.Blocks})");
            log.AppendLine();
        }
        return log.ToString();
    }
    #endregion
}
