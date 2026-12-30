using System.Runtime.CompilerServices;
using GitCacheCleaner.Core;

namespace GitCacheCleaner.Infrastructure;

/// <summary>
/// 仅从本地目录项发现候选，不打开配置或解析 gitfile 目标
/// </summary>
public sealed class RepositoryDiscovery : IRepositoryDiscovery
{
    #region Field
    /// <summary>
    /// 单层枚举入口，允许测试在读取中途模拟设备故障
    /// </summary>
    private readonly Func<string, IEnumerable<FileSystemInfo>> _entries;
    #endregion


    #region Ctor
    /// <summary>
    /// 包含隐藏目录，保留无权访问等枚举错误
    /// </summary>
    public RepositoryDiscovery()
        : this(path => new DirectoryInfo(path).EnumerateFileSystemInfos()) { }

    /// <summary>
    /// 指定单层目录读取方式，仍执行实际路径边界检查
    /// </summary>
    /// <param name="entries">按需产生当前目录项的函数</param>
    internal RepositoryDiscovery(Func<string, IEnumerable<FileSystemInfo>> entries) =>
        _entries = entries;
    #endregion


    #region Override IRepositoryDiscovery
    /// <inheritdoc />
    public async IAsyncEnumerable<DiscoveryResult> DiscoverAsync(
        IReadOnlyList<string> roots,
        IReadOnlyList<string> exclusions,
        bool recursive,
        DiscoveryControl control,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var exclusion in exclusions)
        {
            if (Normalize(exclusion) is not { } path)
            {
                yield return Skip(exclusion, "InvalidExclusion");
                yield break;
            }
            excluded.Add(path);
        }

        var pending = new Stack<string>(roots.Reverse());
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var input))
        {
            await control.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Normalize(input) is not { } path || Path.GetPathRoot(path) == path)
            {
                yield return Skip(input, "UntrustedPath");
                continue;
            }
            if (Excluded(path, excluded) || !visited.Add(path))
                continue;

            // 消费者可能在界面线程请求下一项，同步磁盘读取放在线程池。
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            DiscoveryResult? result;
            try
            {
                result = await InspectAsync(
                        path,
                        recursive ? pending : null,
                        excluded,
                        control,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                result = Skip(path, "AccessDenied");
            }
            catch (IOException)
            {
                result = Skip(path, "StorageUnavailable");
            }
            await control.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result != null)
                yield return result;
        }
    }
    #endregion


    #region 目录标记识别
    /// <summary>
    /// 逐项检查单层目录，确认裸库前不派发其内部目录
    /// </summary>
    /// <param name="path">已规范化的非盘根路径</param>
    /// <param name="pending">待检查目录栈，单目录模式为空</param>
    /// <param name="excluded">本轮排除集合</param>
    /// <param name="control">本轮暂停信号</param>
    /// <param name="token">取消后停止读取目录项</param>
    /// <returns>候选、诊断或无标记时的空值</returns>
    private async ValueTask<DiscoveryResult?> InspectAsync(
        string path,
        Stack<string>? pending,
        HashSet<string> excluded,
        DiscoveryControl control,
        CancellationToken token
    )
    {
        if (!CliTrust.Local(path) || InsideMetadata(path))
            return Skip(path, "UntrustedPath");

        CandidateKind? marker = null;
        bool head = false,
            objects = false,
            refs = false;
        var depth = pending?.Count ?? 0;
        using var entries = _entries(path).GetEnumerator();
        while (true)
        {
            await control.WaitAsync(token).ConfigureAwait(false);
            if (!entries.MoveNext())
                break;
            var entry = entries.Current;
            if (
                excluded.Contains(entry.FullName)
                || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
            )
                continue;

            if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                marker =
                    entry is DirectoryInfo ? CandidateKind.GitDirectory : CandidateKind.GitFile;
                continue;
            }
            if (entry is DirectoryInfo)
            {
                objects |= entry.Name.Equals("objects", StringComparison.OrdinalIgnoreCase);
                refs |= entry.Name.Equals("refs", StringComparison.OrdinalIgnoreCase);
                pending?.Push(entry.FullName);
            }
            else
                head |= entry.Name.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

            if (head && objects && refs)
            {
                while (pending != null && pending.Count > depth)
                    pending.Pop();
                return new(path, CandidateKind.Bare, null);
            }
        }
        return marker is null ? null : new(path, marker, null);
    }
    #endregion


    #region 扫描边界
    /// <summary>
    /// 在访问磁盘前拒绝相对路径、网络路径和设备路径
    /// </summary>
    /// <param name="input">用户输入或枚举路径</param>
    /// <returns>规范盘符路径，无法接受时为空</returns>
    internal static string? Normalize(string input)
    {
        if (
            string.IsNullOrEmpty(input)
            || input.Length < 3
            || !char.IsAsciiLetter(input[0])
            || input[1] != ':'
            || input[2] is not ('\\' or '/')
            || input.AsSpan(2).ContainsAny(':', '\0')
        )
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        }
        catch (Exception error)
            when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 按完整目录段排除，覆盖用户重复指定的子目录
    /// </summary>
    /// <param name="path">规范路径</param>
    /// <param name="excluded">排除集合</param>
    /// <returns>本目录或上级是否命中</returns>
    private static bool Excluded(string path, HashSet<string> excluded)
    {
        if (excluded.Count == 0)
            return false;
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if (excluded.Contains(current))
                return true;
        return false;
    }

    /// <summary>
    /// 防止直接选择管理目录或裸库对象子树绕过递归剪枝
    /// </summary>
    /// <param name="path">逐层检查过重解析点的路径</param>
    /// <returns>是否位于管理目录内</returns>
    private static bool InsideMetadata(string path)
    {
        for (var current = new DirectoryInfo(path); current != null; current = current.Parent)
        {
            if (current.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return true;
            if (
                current.Name.Equals("objects", StringComparison.OrdinalIgnoreCase)
                && current.Parent is { } parent
                && File.Exists(Path.Combine(parent.FullName, "HEAD"))
            )
                return true;
        }
        return false;
    }

    /// <summary>
    /// 以稳定原因码报告局部缺口，避免输出系统异常文本
    /// </summary>
    /// <param name="path">跳过的位置</param>
    /// <param name="code">阻断原因</param>
    /// <returns>无候选身份的诊断项</returns>
    private static DiscoveryResult Skip(string path, string code) =>
        new(
            path,
            null,
            new Diagnostic(
                code,
                path,
                "目录未完成检查",
                [RepositoryAction.Analyze],
                true,
                "检查路径、设备及访问权限后重新扫描"
            )
        );
    #endregion
}
