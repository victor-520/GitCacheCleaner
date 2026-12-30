using System.Text.Json;
using System.Text.Json.Serialization;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 只保存可重复使用的本地偏好，扫描授权由调用方逐轮给出
/// </summary>
/// <param name="Roots">候选根目录</param>
/// <param name="Exclusions">跳过的子树</param>
/// <param name="Git">手选 Git，空值自动探测</param>
/// <param name="Lfs">手选 Git LFS</param>
/// <param name="Sizer">手选 git-sizer</param>
/// <param name="Language">界面语言</param>
/// <param name="Theme">配色方案</param>
/// <param name="MinimumFreeBytes">额外的可用空间下限，不降低内置安全预算</param>
/// <param name="Concurrency">同时读取的仓库上限</param>
/// <param name="Fsck">请求受限完整性分析</param>
/// <param name="AnalyzeSize">请求历史规模统计</param>
public sealed record ScanSettings(
    string[] Roots,
    string[] Exclusions,
    string? Git = null,
    string? Lfs = null,
    string? Sizer = null,
    string Language = "zh-CN",
    string Theme = "System",
    long MinimumFreeBytes = 0,
    int Concurrency = 2,
    bool Fsck = false,
    bool AnalyzeSize = false
)
{
    #region Field
    /// <summary>
    /// 仅在扫描工作任务的执行上下文中选择工具，避免并发轮次互相修改路径
    /// </summary>
    internal static readonly AsyncLocal<ScanSettings?> Active = new();
    #endregion

    #region 工具选择
    /// <summary>
    /// 手选工具仍须通过 CLI 的安装来源检查
    /// </summary>
    /// <param name="kind">查询种类</param>
    /// <returns>用户偏好路径或自动探测标记</returns>
    internal string? Selected(ToolKind kind) =>
        kind switch
        {
            ToolKind.Git => Git,
            ToolKind.GitLfs => Lfs,
            ToolKind.GitSizer => Sizer,
            _ => null,
        };
    #endregion

    #region 偏好校验
    /// <summary>
    /// 复制集合后按白名单验证，排除项损坏时拒绝整组范围
    /// </summary>
    /// <returns>可供本轮独立使用的副本</returns>
    internal ScanSettings Checked()
    {
        static bool Local(string? path) =>
            path is { Length: > 3 }
            && RepositoryDiscovery.Normalize(path) == Path.TrimEndingDirectorySeparator(path)
            && !path.AsSpan(3).ContainsAny("@=<>\"|?*")
            && !path.Any(char.IsControl)
            && !path.Split('\\').Any(p => p.EndsWith('.') || p.EndsWith(' '));
        static bool Tool(string? path, string name) =>
            path == null
            || Local(path)
                && string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase);
        var copy = this with
        {
            Roots = Roots?.ToArray() ?? throw new InvalidDataException(),
            Exclusions = Exclusions?.ToArray() ?? throw new InvalidDataException(),
        };
        if (
            !copy.Roots.All(Local)
            || !copy.Exclusions.All(Local)
            || !Tool(Git, "git.exe")
            || !Tool(Lfs, "git-lfs.exe")
            || !Tool(Sizer, "git-sizer.exe")
            || Language is not ("zh-CN" or "en-US")
            || Theme is not ("Light" or "Dark" or "System")
            || MinimumFreeBytes < 0
            || Concurrency is < 1 or > 8
        )
            throw new InvalidDataException("设置值不在允许范围内");
        return copy;
    }
    #endregion
}

/// <summary>
/// 保存当前用户的设置及仅包含轮次、阶段和数量的日志
/// </summary>
public sealed class ScanStore
{
    #region Field
    /// <summary>
    /// 拒绝重复字段、未知字段及缺失的必填范围
    /// </summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>
    /// 已有的本地父目录，测试时由夹具注入
    /// </summary>
    private readonly string _parent;
    #endregion

    #region Ctor
    /// <summary>
    /// 使用当前用户的本地应用数据目录
    /// </summary>
    public ScanStore()
        : this(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) { }

    /// <summary>
    /// 将测试写入限制在隔离目录内
    /// </summary>
    /// <param name="parent">已核验的本地目录</param>
    internal ScanStore(string parent) => _parent = parent;
    #endregion

    #region 用户设置
    /// <summary>
    /// 文件不可用或校验失败时返回空范围并禁用深度分析
    /// </summary>
    /// <returns>已验证设置或安全默认值</returns>
    public ScanSettings Load()
    {
        try
        {
            using var stream = File.OpenRead(Target("settings.json"));
            if (
                stream.Length <= 1048576
                && JsonSerializer.Deserialize<ScanSettings>(stream, Options) is { } settings
            )
                return settings.Checked();
        }
        catch (Exception e)
            when (e
                    is JsonException
                        or IOException
                        or InvalidDataException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            ) { }
        return new([], []);
    }

    /// <summary>
    /// 同目录独占新文件，刷盘成功后一次替换目标
    /// </summary>
    /// <param name="settings">只包含可持久化偏好</param>
    public void Save(ScanSettings settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings.Checked(), Options);
        if (bytes.Length > 1048576)
            throw new InvalidDataException();
        var target = Target("settings.json");
        var temp = target + "." + Guid.NewGuid().ToString("N");
        bool created = false;
        try
        {
            using (
                var stream = new FileStream(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, target, true);
            created = false;
        }
        finally
        {
            if (created && CliTrust.Local(temp))
                File.Delete(temp);
        }
    }
    #endregion

    #region 扫描日志
    /// <summary>
    /// 不接收路径、原始输出或异常文本，日志不可写时不影响扫描
    /// </summary>
    /// <param name="progress">本轮结构化进度</param>
    internal void Log(ScanProgress progress)
    {
        try
        {
            File.AppendAllText(
                Target("scan.log"),
                $"{progress.Timestamp:O} {progress.ScanId:N} {progress.Stage} {progress.Processed}\n"
            );
        }
        catch (Exception e)
            when (e
                    is IOException
                        or UnauthorizedAccessException
                        or ArgumentException
                        or NotSupportedException
            ) { }
    }
    #endregion

    #region 落盘边界
    /// <summary>
    /// 验证父目录与目标，拒绝沿重解析点写出
    /// </summary>
    /// <param name="name">内部固定文件名</param>
    /// <returns>应用私有文件路径</returns>
    private string Target(string name)
    {
        if (!CliTrust.Local(_parent))
            throw new UnauthorizedAccessException();
        var folder = Path.Join(_parent, "GitCacheCleaner");
        Directory.CreateDirectory(folder);
        if (!CliTrust.Local(folder))
            throw new UnauthorizedAccessException();
        var path = Path.Join(folder, name);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException();
        }
        catch (FileNotFoundException) { }
        return path;
    }
    #endregion
}
